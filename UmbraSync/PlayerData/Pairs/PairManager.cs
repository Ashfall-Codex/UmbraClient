using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Comparer;
using UmbraSync.API.Data.Enum;
using UmbraSync.API.Data.Extensions;
using UmbraSync.API.Dto.Group;
using UmbraSync.API.Dto.User;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Modules.Discovery.Services;
using UmbraSync.PlayerData.Factories;
using UmbraSync.Services;
using UmbraSync.Services.Events;
using UmbraSync.Services.Mediator;

namespace UmbraSync.PlayerData.Pairs;

public sealed class PairManager : DisposableMediatorSubscriberBase
{
    private readonly ConcurrentDictionary<UserData, Pair> _allClientPairs = new(UserDataComparer.Instance);
    private readonly ConcurrentDictionary<string, Pair> _pairsByUid = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<GroupData, GroupFullInfoDto> _allGroups = new(GroupDataComparer.Instance);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingOffline = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OnlineUserCharaDataDto> _pendingCharacterData = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (UserPermissions Permissions, long UntilMs)> _permissionsToRestore = new(StringComparer.Ordinal);
    private const long PermissionsRestoreWindowMs = 15_000;
    private static readonly TimeSpan OfflineDebounce = TimeSpan.FromSeconds(2);
    private readonly ConcurrentQueue<DateTime> _offlineBurstEvents = new();
    private static readonly TimeSpan OfflineBurstWindow = TimeSpan.FromSeconds(1);
    private const int OfflineBurstThreshold = 5;
    private DateTime _burstSuppressUntil = DateTime.MinValue;
    private readonly UmbraConfigService _configurationService;
    private readonly IContextMenu _dalamudContextMenu;
    private readonly NearbyDiscoveryService? _nearbyDiscoveryService;
    private readonly AutoDetectRequestService? _autoDetectRequestService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IServiceProvider _serviceProvider;
    private readonly PairFactory _pairFactory;
    private Lazy<List<Pair>> _directPairsInternal;
    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> _groupPairsInternal;
    private static readonly TimeSpan LazyRecreateDebounce = TimeSpan.FromMilliseconds(150);
    private CancellationTokenSource? _lazyRecreateDebounceCts;
    private readonly Lock _lazyRecreateLock = new();
    private bool _lazyRecreateScheduled;
    private int _pendingLazyRecreateCount;
    private volatile bool _bootstrapInProgress;
    private static readonly TimeSpan GroupReapplyThrottleDelay = TimeSpan.FromMilliseconds(100);
    private const int MaxConcurrentGroupReapplies = 5;
    private readonly ConcurrentQueue<Pair> _pendingGroupReapplies = new();
    private CancellationTokenSource? _groupReapplyCts;
    private readonly Lock _groupReapplyLock = new();
    private bool _groupReapplyProcessing;

    public PairManager(ILogger<PairManager> logger, PairFactory pairFactory,
                UmbraConfigService configurationService, MareMediator mediator,
                IContextMenu dalamudContextMenu, DalamudUtilService dalamudUtilService,
                IServiceProvider serviceProvider,
                NearbyDiscoveryService? nearbyDiscoveryService = null,
                AutoDetectRequestService? autoDetectRequestService = null) : base(logger, mediator)
    {
        _pairFactory = pairFactory;
        _configurationService = configurationService;
        _dalamudContextMenu = dalamudContextMenu;
        _nearbyDiscoveryService = nearbyDiscoveryService;
        _autoDetectRequestService = autoDetectRequestService;
        _dalamudUtilService = dalamudUtilService;
        _serviceProvider = serviceProvider;
        Mediator.Subscribe<DisconnectedMessage>(this, (_) => ClearPairs());
        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();

        _dalamudContextMenu.OnMenuOpened += DalamudContextMenuOnOnOpenGameObjectContextMenu;
    }

    public List<Pair> DirectPairs => _directPairsInternal.Value;

    public Dictionary<GroupFullInfoDto, List<Pair>> GroupPairs => _groupPairsInternal.Value;
    // Conserve la comparaison par GID (GroupDataComparer) : sinon un renommage de syncshell change
    // l'égalité du record GroupData (qui inclut l'Alias) et casse les lookups Groups[group] alors
    // que l'entrée existe toujours sous le même GID.
    public Dictionary<GroupData, GroupFullInfoDto> Groups => _allGroups.ToDictionary(k => k.Key, k => k.Value, GroupDataComparer.Instance);

    public void AddGroup(GroupFullInfoDto dto)
    {
        _allGroups[dto.Group] = dto;
        RecreateLazyDebounced();
    }

    public void AddGroupPair(GroupPairFullInfoDto dto, bool isInitialLoad = false)
    {
        if (!_allClientPairs.ContainsKey(dto.User))
        {
            var newPair = _pairFactory.Create(dto.User);
            _allClientPairs[dto.User] = newPair;
            _pairsByUid[dto.User.UID] = newPair;
        }

        var pair = _allClientPairs[dto.User];
        var group = _allGroups[dto.Group];
        var prevPaused = pair.IsPaused;
        pair.GroupPair[group] = dto;

        if (!pair.IsPaused)
        {
            pair.ApplyLastReceivedData(forced: true);
        }
        else if (!prevPaused && pair.IsPaused)
        {
            Mediator.Publish(new PlayerVisibilityMessage(pair.Ident, IsVisible: false, Invalidate: true));
        }

        RecreateLazyDebounced();

        if (!isInitialLoad)
        {
            Mediator.Publish(new ApplyDefaultGroupPermissionsMessage(dto));
        }
    }

    private bool ExternalPluginHandlesSheetFor(uint objectId)
    {
        if (!_configurationService.Current.ShareRpProfileWithPlugins) return false;

        var pluginInterface = _serviceProvider.GetRequiredService<IDalamudPluginInterface>();

        try
        {
            return pluginInterface
                .GetIpcSubscriber<uint, bool>("MasterEvent.Profile.HandlesSheetFor")
                .InvokeFunc(objectId);
        }
        catch
        {
            // Point d'entrée par cible absent : plugin plus ancien, ou pas installé du tout.
        }

        try
        {
            return pluginInterface
                .GetIpcSubscriber<bool>("MasterEvent.Profile.HandlesSheets")
                .InvokeFunc();
        }
        catch
        {
            // Plugin absent ou point d'entrée non publié : cas courant, pas une anomalie.
            return false;
        }
    }

    public Pair? GetVisiblePairByObjectId(uint objectId)
    {
        if (objectId is 0 or uint.MaxValue) return null;

        return _allClientPairs.Values
            .FirstOrDefault(p => p.IsVisible && p.GetPlayerCharacterId() == objectId);
    }

    public Pair? GetPairByUID(string uid)
    {
        return _pairsByUid.TryGetValue(uid, out var pair) ? pair : null;
    }

    public bool IsAlreadyDirectPaired(string uid) => GetPairByUID(uid)?.UserPair != null;

    public void RestorePermissionsOnReturn(string uid, UserPermissions permissions)
        => _permissionsToRestore[uid] = (permissions, Environment.TickCount64 + PermissionsRestoreWindowMs);

    public void ForgetPermissionsToRestore(string uid) => _permissionsToRestore.TryRemove(uid, out _);

    public void AddUserPair(UserPairDto dto)
    {
        if (_permissionsToRestore.TryRemove(dto.User.UID, out var kept) && Environment.TickCount64 < kept.UntilMs)
            dto.OwnPermissions = kept.Permissions;

        bool isNewUser = !_allClientPairs.ContainsKey(dto.User);
        if (isNewUser)
        {
            var newPair = _pairFactory.Create(dto.User);
            _allClientPairs[dto.User] = newPair;
            _pairsByUid[dto.User.UID] = newPair;
        }

        var pair = _allClientPairs[dto.User];
        var prevPaused = pair.IsPaused;
        bool isNewDirectPair = pair.UserPair == null;
        pair.UserPair = dto;

        if (!pair.IsPaused)
        {
            pair.ApplyLastReceivedData(forced: true);
        }
        else if (!prevPaused && pair.IsPaused)
        {
            Mediator.Publish(new PlayerVisibilityMessage(pair.Ident, IsVisible: false, Invalidate: true));
        }

        RecreateLazyDebounced();

        if (isNewUser) Mediator.Publish(new ApplyDefaultPairPermissionsMessage(dto));
        if (isNewDirectPair) Mediator.Publish(new DirectPairAddedMessage(dto.User));
    }

    public void AddUserPair(UserFullPairDto dto, IReadOnlyDictionary<string, GroupFullInfoDto>? groupsByGid = null)
    {
        if (!_allClientPairs.ContainsKey(dto.User))
        {
            var newPair = _pairFactory.Create(dto.User);
            _allClientPairs[dto.User] = newPair;
            _pairsByUid[dto.User.UID] = newPair;
        }

        var pair = _allClientPairs[dto.User];
        var prevPaused = pair.IsPaused;

        // pair.UserPair n'est positionné que pour les pairs directs (Bidirectional/OneSided).
        // Pour un pair purement implicite via syncshell (IndividualPairStatus.None), on laisse UserPair null
        // sinon IsAlreadyDirectPaired() et la logique IsPaused considéreraient à tort le pair comme direct.
        if (dto.IndividualPairStatus != IndividualPairStatus.None)
        {
            pair.UserPair = new UserPairDto(dto.User, dto.IndividualPairStatus, dto.OwnPermissions, dto.OtherPermissions);
        }
        else
        {
            pair.MemberOwnPermissions = dto.OwnPermissions;
            pair.MemberOtherPermissions = dto.OtherPermissions;
        }

        pair.SetGroups(dto.GIDs);

        // Au bootstrap, le serveur enrichit GroupFullInfoDto.GroupPairUserInfos avec les flags pinned/mod
        // de chaque syncshell jointe. On peut donc materialiser pair.GroupPair[group] sans GroupsGetUsersInGroup × N.
        // Les GroupUserPermissions par-membre sont initialisés à NoneSet ; les events runtime les mettent à jour.
        if (groupsByGid != null)
        {
            foreach (var gid in dto.GIDs)
            {
                if (!groupsByGid.TryGetValue(gid, out var groupDto))
                {
                    Logger.LogWarning("Bootstrap : GID {gid} listé pour {uid} mais absent de GroupsGetAll (désync RPC)", gid, dto.User.UID);
                    continue;
                }
                var pairUserInfo = groupDto.GroupPairUserInfos.TryGetValue(dto.User.UID, out var info) ? info : GroupUserInfo.None;
                pair.GroupPair[groupDto] = new GroupPairFullInfoDto(groupDto.Group, dto.User, pairUserInfo, GroupUserPermissions.NoneSet);
            }
        }

        if (!pair.IsPaused)
        {
            pair.ApplyLastReceivedData(forced: true);
        }
        else if (!prevPaused && pair.IsPaused)
        {
            Mediator.Publish(new PlayerVisibilityMessage(pair.Ident, IsVisible: false, Invalidate: true));
        }

        RecreateLazyDebounced();
    }

    /// <summary>
    /// Bootstrap atomique au connect : applique groupes + pairs + presence en une passe
    /// avec un seul recompute lazy à la fin (au lieu de 50+ debounced).
    /// L'UI ne voit pas d'état intermédiaire pendant l'apply.
    ///
    /// Le buffering des callbacks runtime (Client_UserSendOnline etc. reçus pendant le bootstrap)
    /// est déjà géré par BeginBootstrap/DrainBootstrapCallbacks au niveau ApiController.
    /// </summary>
    public void ApplyBootstrapSnapshot(
        IReadOnlyList<GroupFullInfoDto> groups,
        IReadOnlyList<UserFullPairDto> pairs,
        IReadOnlyList<OnlineUserIdentDto> online)
    {
        var groupsByGid = groups.ToDictionary(g => g.Group.GID, StringComparer.Ordinal);

        _bootstrapInProgress = true;
        try
        {
            foreach (var entry in groups)
            {
                Logger.LogDebug("Bootstrap group: {entry}", entry);
                AddGroup(entry);
            }

            foreach (var userPair in pairs)
            {
                Logger.LogDebug("Bootstrap pair: {userPair}", userPair);
                AddUserPair(userPair, groupsByGid);
            }

            foreach (var entry in online)
            {
                Logger.LogDebug("Bootstrap pair online: {pair}", entry);
                MarkPairOnline(entry, sendNotif: false);
            }
        }
        finally
        {
            _bootstrapInProgress = false;
            RecreateLazyImmediate();
        }
    }

    public void UpdateIndividualPairStatus(UserIndividualPairStatusDto dto)
    {
        var pair = GetPairByUID(dto.User.UID);
        if (pair?.UserPair == null) return;
        pair.UserPair = pair.UserPair with { IndividualPairStatus = dto.IndividualPairStatus };
        RecreateLazyDebounced();
    }

    public void ClearPairs()
    {
        Logger.LogDebug("Clearing all Pairs");
        DisposePairs();
        _allClientPairs.Clear();
        _pairsByUid.Clear();
        _allGroups.Clear();
        _pendingCharacterData.Clear();
        _permissionsToRestore.Clear();
        RecreateLazyImmediate(); // Immédiat car nettoyage complet
    }

    public List<Pair> GetOnlineUserPairs() => _allClientPairs
        .Where(p => p.Value.IsOnline)
        .Select(p => p.Value)
        .ToList();

    public int GetVisibleUserCount() => _allClientPairs.Count(p => p.Value.IsVisible);

    public List<UserData> GetVisibleUsers() => _allClientPairs
        .Where(p => p.Value.IsVisible && p.Value.IsOnline)
        .Select(p => p.Key).ToList();

    public void MarkPairOffline(UserData user)
    {
        // Debounce offline to prevent brief server-side offline bursts from causing UI disconnect flicker
        var uid = user.UID;
        if (string.IsNullOrEmpty(uid)) return;

        // Track burst of offlines to coalesce visual updates on mass refresh
        var now = DateTime.UtcNow;
        _offlineBurstEvents.Enqueue(now);
        while (_offlineBurstEvents.TryPeek(out var ts) && (now - ts) > OfflineBurstWindow)
        {
            _ = _offlineBurstEvents.TryDequeue(out _);
        }
        if (_offlineBurstEvents.Count >= OfflineBurstThreshold)
        {
            var until = now.Add(OfflineDebounce);
            if (until > _burstSuppressUntil)
            {
                _burstSuppressUntil = until;
            }
        }

        // Cancel any existing pending offline for this UID
        if (_pendingOffline.TryRemove(uid, out var existingCts))
        {
            try
            {
                existingCts.Cancel();
                existingCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Intentionally ignored: CTS may already be disposed due to a concurrent race
            }
        }

        var cts = new CancellationTokenSource();
        _pendingOffline[uid] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                // Extend delay if we are currently within a detected burst window
                var delayUntil = _burstSuppressUntil;
                var extraDelay = delayUntil > DateTime.UtcNow ? delayUntil - DateTime.UtcNow : TimeSpan.Zero;
                var finalDelay = extraDelay > OfflineDebounce ? extraDelay : OfflineDebounce;
                await Task.Delay(finalDelay, cts.Token).ConfigureAwait(false);

                // After debounce, if still pending and pair exists, mark truly offline
                if (!_allClientPairs.TryGetValue(user, out var pair)) return;

                Mediator.Publish(new ClearProfileDataMessage(pair.UserData));
                pair.MarkOffline();

                RecreateLazyDebounced();
            }
            catch (OperationCanceledException)
            {
                // ignored: offline was canceled due to online signal
            }
            catch (ObjectDisposedException)
            {
                // ignored: CTS was disposed by a concurrent call - this is expected during rapid pause/unpause
                Logger.LogTrace("CancellationTokenSource disposed during MarkPairOffline for {uid}", uid);
            }
            finally
            {
                // Clean up token only if it's still our CTS
                _pendingOffline.TryRemove(KeyValuePair.Create(uid, cts));
                try
                {
                    cts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed - safe to ignore
                }
            }
        });
    }

    internal void CancelPendingOffline(string uid)
    {
        if (!string.IsNullOrEmpty(uid) && _pendingOffline.TryRemove(uid, out var existingCts))
        {
            try
            {
                existingCts.Cancel();
                existingCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Intentionally ignored
            }
        }
    }

    public void MarkPairOnline(OnlineUserIdentDto dto, bool sendNotif = true)
    {
        CancelPendingOffline(dto.User.UID);
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            if (Logger.IsEnabled(LogLevel.Debug))
                Logger.LogDebug("No user found for {uid}, ignoring online signal (no existing pair)", dto.User.UID);
            return;
        }

        Mediator.Publish(new ClearProfileDataMessage(dto.User));

        // Reconnexion sur un autre personnage sans passage hors ligne (crash, timeout serveur) :
        // l'ancien handler vise encore l'ancien personnage, on le remplace au lieu de le réappliquer.
        if (pair.IsOnline && !string.IsNullOrEmpty(pair.Ident)
            && !string.Equals(pair.Ident, dto.Ident, StringComparison.Ordinal))
        {
            Logger.LogInformation("Pair {uid} came online with a different character, recreating its handler", dto.User.UID);
            pair.MarkOffline();
            pair.LastReceivedCharacterData = null;
        }

        if (pair.HasCachedPlayer)
        {
            if (Logger.IsEnabled(LogLevel.Trace))
                Logger.LogTrace("Player {uid} already has cached player, forcing reapplication of data", dto.User.UID);
            pair.ApplyLastReceivedData(forced: true);
            Mediator.Publish(new PairOnlineMessage(dto.User));
            RecreateLazyImmediate(); // Immédiat pour la réactivité lors de la connexion
            return;
        }
        pair.CreateCachedPlayer(dto);

        if (sendNotif && _configurationService.Current.ShowOnlineNotifications
            && (_configurationService.Current.ShowOnlineNotificationsOnlyForIndividualPairs && pair.UserPair != null
            || !_configurationService.Current.ShowOnlineNotificationsOnlyForIndividualPairs)
            && (_configurationService.Current.ShowOnlineNotificationsOnlyForNamedPairs && !string.IsNullOrEmpty(pair.GetNote())
            || !_configurationService.Current.ShowOnlineNotificationsOnlyForNamedPairs))
        {
            string? note = pair.GetNoteOrName();
            var who = !string.IsNullOrEmpty(note)
                ? $"{note} ({pair.UserData.AliasOrUID})"
                : pair.UserData.AliasOrUID;
            Mediator.Publish(new NotificationMessage(Loc.Get("Notification.PairOnline.Title"), Loc.Get("Notification.PairOnline.Body", who),
                NotificationType.Info, TimeSpan.FromSeconds(5)));
        }

        pair.ApplyLastReceivedData(forced: true);

        Mediator.Publish(new PairOnlineMessage(dto.User));

        RecreateLazyImmediate(); // Immédiat pour la réactivité lors de la connexion
    }

    public void ReceiveCharaData(OnlineUserCharaDataDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            if (Logger.IsEnabled(LogLevel.Debug))
                Logger.LogDebug("No user found for {uid}, queuing character data for later", dto.User.UID);
            _pendingCharacterData[dto.User.UID] = dto;
            return;
        }

        _pendingCharacterData.TryRemove(dto.User.UID, out _);
        Mediator.Publish(new EventMessage(new Event(pair.UserData, nameof(PairManager), EventSeverity.Informational, "Received Character Data")));
        pair.ApplyData(dto);
    }

    public void ApplyPendingCharacterData()
    {
        foreach (var pending in _pendingCharacterData.ToArray())
        {
            if (_allClientPairs.Values.FirstOrDefault(p => string.Equals(p.UserData.UID, pending.Key, StringComparison.Ordinal)) is { } pair)
            {
                Logger.LogInformation("Applying pending character data for {uid}", pending.Key);
                _pendingCharacterData.TryRemove(pending.Key, out _);
                Mediator.Publish(new EventMessage(new Event(pair.UserData, nameof(PairManager), EventSeverity.Informational, "Applied Pending Character Data")));
                pair.ApplyData(pending.Value);
            }
        }
    }

    public void RemoveGroup(GroupData data)
    {
        _allGroups.TryRemove(data, out _);

        foreach (var item in _allClientPairs.ToList())
        {
            foreach (var grpPair in item.Value.GroupPair.Select(k => k.Key).Where(grpPair => GroupDataComparer.Instance.Equals(grpPair.Group, data)).ToList())
            {
                _allClientPairs[item.Key].GroupPair.Remove(grpPair);
            }

            if (!_allClientPairs[item.Key].HasAnyConnection() && _allClientPairs.TryRemove(item.Key, out var pair))
            {
                _pairsByUid.TryRemove(item.Key.UID, out _);
                pair.MarkOffline();
            }
        }

        RecreateLazyDebounced();
    }

    public void RemoveGroupPair(GroupPairDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            var group = _allGroups[dto.Group];
            pair.GroupPair.Remove(group);

            if (!pair.HasAnyConnection())
            {
                pair.MarkOffline();
                _allClientPairs.TryRemove(dto.User, out _);
                _pairsByUid.TryRemove(dto.User.UID, out _);
            }
        }

        RecreateLazyDebounced();
    }

    public void RemoveUserPair(UserDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            if (pair.UserPair != null)
            {
                pair.MemberOwnPermissions = UserPermissions.NoneSet;
                pair.MemberOtherPermissions = pair.UserPair.OtherPermissions;
            }

            pair.UserPair = null;

            if (!pair.HasAnyConnection())
            {
                pair.MarkOffline();
                _allClientPairs.TryRemove(dto.User, out _);
                _pairsByUid.TryRemove(dto.User.UID, out _);
            }
        }

        RecreateLazyDebounced();
    }

    public void SetGroupInfo(GroupInfoDto dto)
    {
        if (!_allGroups.TryGetValue(dto.Group, out var groupInfo))
        {
            return;
        }

        groupInfo.Group = dto.Group;
        groupInfo.Owner = dto.Owner;
        groupInfo.GroupPermissions = dto.GroupPermissions;
        groupInfo.MaxUserCount = dto.MaxUserCount;
        groupInfo.AutoDetectVisible = dto.AutoDetectVisible;
        groupInfo.PasswordTemporarilyDisabled = dto.PasswordTemporarilyDisabled;
        groupInfo.IsTemporary = dto.IsTemporary;
        groupInfo.ExpiresAt = dto.ExpiresAt;

        RecreateLazyDebounced();
    }

    public void UpdatePairPermissions(UserPermissionsDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            if (Logger.IsEnabled(LogLevel.Debug))
                Logger.LogDebug("No user found for {uid}, ignoring permission update", dto.User.UID);
            return;
        }

        if (!pair.CanSetIndividualPermissions)
        {
            Logger.LogDebug("No direct or syncshell pair for {dto}, ignoring permission update", dto);
            return;
        }

        var prevPaused = pair.IsPaused;
        var prevPermissions = pair.OtherPermissions;
        if (pair.OtherPermissions.IsPaused() != dto.Permissions.IsPaused()
            || pair.OtherPermissions.IsPaired() != dto.Permissions.IsPaired())
        {
            Mediator.Publish(new ClearProfileDataMessage(dto.User));
        }

        pair.SetOtherPermissions(dto.Permissions);

        Logger.LogTrace("UpdatePairPermissions: Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}. Global IsPaused: {global}",
            pair.OtherPermissions.IsPaused(),
            pair.OtherPermissions.IsDisableAnimations(),
            pair.OtherPermissions.IsDisableSounds(),
            pair.OtherPermissions.IsDisableVFX(),
            pair.IsPaused);

        bool pauseChanged = prevPaused != pair.IsPaused;
        bool filterChanged = prevPermissions.IsDisableAnimations() != dto.Permissions.IsDisableAnimations()
            || prevPermissions.IsDisableSounds() != dto.Permissions.IsDisableSounds()
            || prevPermissions.IsDisableVFX() != dto.Permissions.IsDisableVFX();

        if (pauseChanged || filterChanged)
        {
            if (!pair.IsPaused)
            {
                CancelPendingOffline(pair.UserData.UID);
                Logger.LogDebug("UpdatePairPermissions: triggering forced reapplication for {uid}", pair.UserData.UID);
                pair.ApplyLastReceivedData(forced: true);
            }
            else if (pauseChanged && pair.IsPaused)
            {
                Logger.LogDebug("UpdatePairPermissions: triggering invalidation for {uid}", pair.UserData.UID);
                Mediator.Publish(new PlayerVisibilityMessage(pair.Ident, IsVisible: false, Invalidate: true));
            }
        }

        RecreateLazyDebounced();
    }

    public void UpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            if (Logger.IsEnabled(LogLevel.Debug))
                Logger.LogDebug("No user found for {uid}, ignoring self permission update", dto.User.UID);
            return;
        }

        if (!pair.CanSetIndividualPermissions)
        {
            Logger.LogDebug("No direct or syncshell pair for {dto}, ignoring self permission update", dto);
            return;
        }

        var prevPaused = pair.IsPaused;
        var prevPermissions = pair.OwnPermissions;
        if (pair.OwnPermissions.IsPaused() != dto.Permissions.IsPaused()
            || pair.OwnPermissions.IsPaired() != dto.Permissions.IsPaired())
        {
            Mediator.Publish(new ClearProfileDataMessage(dto.User));
        }

        pair.SetOwnPermissions(dto.Permissions);

        Logger.LogTrace("UpdateSelfPairPermissions: Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}. Global IsPaused: {global}",
            pair.OwnPermissions.IsPaused(),
            pair.OwnPermissions.IsDisableAnimations(),
            pair.OwnPermissions.IsDisableSounds(),
            pair.OwnPermissions.IsDisableVFX(),
            pair.IsPaused);

        bool pauseChanged = prevPaused != pair.IsPaused;
        bool filterChanged = prevPermissions.IsDisableAnimations() != dto.Permissions.IsDisableAnimations()
            || prevPermissions.IsDisableSounds() != dto.Permissions.IsDisableSounds()
            || prevPermissions.IsDisableVFX() != dto.Permissions.IsDisableVFX();

        if (pauseChanged || filterChanged)
        {
            if (!pair.IsPaused)
            {
                CancelPendingOffline(pair.UserData.UID);
                Logger.LogDebug("UpdateSelfPairPermissions: triggering forced reapplication for {uid}", pair.UserData.UID);
                pair.ApplyLastReceivedData(forced: true);
            }
            else if (pauseChanged && pair.IsPaused)
            {
                Logger.LogDebug("UpdateSelfPairPermissions: triggering invalidation for {uid}", pair.UserData.UID);
                Mediator.Publish(new PlayerVisibilityMessage(pair.Ident, IsVisible: false, Invalidate: true));
            }
        }

        RecreateLazyDebounced();
    }

    internal void ReceiveUploadStatus(UserDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var existingPair) && existingPair.IsVisible && !existingPair.IsPaused)
        {
            existingPair.SetIsUploading();
        }
    }

    internal void SetGroupPairStatusInfo(GroupPairUserInfoDto dto)
    {
        if (!_allGroups.TryGetValue(dto.Group, out var group))
        {
            Logger.LogDebug("No group found for {dto}, ignoring status info", dto);
            return;
        }

        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            if (Logger.IsEnabled(LogLevel.Debug))
                Logger.LogDebug("No user found for {uid}, ignoring status info", dto.User.UID);
            return;
        }

        if (!pair.GroupPair.TryGetValue(group, out var groupPair))
        {
            Logger.LogDebug("User {user} not in group {group}, ignoring status info", dto.User, dto.Group);
            return;
        }

        groupPair.GroupPairStatusInfo = dto.GroupUserInfo;
        RecreateLazyDebounced();
    }

    internal void SetGroupPairUserPermissions(GroupPairUserPermissionDto dto)
    {
        if (!_allGroups.TryGetValue(dto.Group, out var group))
        {
            Logger.LogDebug("No group found for {dto}, ignoring group pair permissions update", dto);
            return;
        }

        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            Logger.LogDebug("No user found for {dto}, ignoring group pair permissions update", dto);
            return;
        }

        if (!pair.GroupPair.TryGetValue(group, out var groupPair))
        {
            Logger.LogDebug("User {user} not in group {group}, ignoring group pair permissions update", dto.User, dto.Group);
            return;
        }

        var prevPermissions = groupPair.GroupUserPermissions;
        bool pauseChanged = prevPermissions.IsPaused() != dto.GroupPairPermissions.IsPaused();
        bool filterChanged = prevPermissions.IsDisableAnimations() != dto.GroupPairPermissions.IsDisableAnimations()
            || prevPermissions.IsDisableSounds() != dto.GroupPairPermissions.IsDisableSounds()
            || prevPermissions.IsDisableVFX() != dto.GroupPairPermissions.IsDisableVFX();
        bool wasPaused = pair.IsPaused;

        groupPair.GroupUserPermissions = dto.GroupPairPermissions;

        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("SetGroupPairUserPermissions: Group {gid}, User {uid}. Paused: {paused}, Global IsPaused: {global}",
                dto.Group.GID, pair.UserData.UID, groupPair.GroupUserPermissions.IsPaused(), pair.IsPaused);

        if (pauseChanged || filterChanged)
        {
            bool nowPaused = pair.IsPaused;
            if (!wasPaused && nowPaused)
            {
                Logger.LogDebug("SetGroupPairUserPermissions: pair {uid} became fully paused, invalidating", pair.UserData.UID);
                Mediator.Publish(new PlayerVisibilityMessage(pair.Ident, IsVisible: false, Invalidate: true));
            }
            else if (wasPaused && !nowPaused)
            {
                CancelPendingOffline(pair.UserData.UID);
                Logger.LogDebug("SetGroupPairUserPermissions: pair {uid} became active, reapplying", pair.UserData.UID);
                pair.ApplyLastReceivedData(forced: true);
            }
            else if (!nowPaused && filterChanged)
            {
                CancelPendingOffline(pair.UserData.UID);
                Logger.LogDebug("SetGroupPairUserPermissions: filters changed for active pair {uid}, reapplying", pair.UserData.UID);
                pair.ApplyLastReceivedData(forced: true);
            }
        }
        RecreateLazyDebounced();
    }

    internal void SetGroupPermissions(GroupPermissionDto dto)
    {
        if (!_allGroups.TryGetValue(dto.Group, out var groupInfo))
        {
            Logger.LogDebug("No group found for {dto}, ignoring group permissions update", dto);
            return;
        }

        var pairsInGroup = GroupPairs.TryGetValue(groupInfo, out var pairs) ? pairs : new List<Pair>();

        var prevPermissions = groupInfo.GroupPermissions;

        bool pauseChanged = prevPermissions.IsPaused() != dto.Permissions.IsPaused();
        bool filterChanged = prevPermissions.IsDisableAnimations() != dto.Permissions.IsDisableAnimations()
            || prevPermissions.IsDisableSounds() != dto.Permissions.IsDisableSounds()
            || prevPermissions.IsDisableVFX() != dto.Permissions.IsDisableVFX();

        Dictionary<string, bool>? prevPauseStates = null;
        if (pauseChanged)
        {
            prevPauseStates = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var p in pairsInGroup)
                prevPauseStates[p.UserData.UID] = p.IsPaused;
        }

        groupInfo.GroupPermissions = dto.Permissions;

        if (pauseChanged || filterChanged)
        {
            RecreateLazyDebounced();
            var pairsToReapply = new List<Pair>();
            foreach (var p in pairsInGroup)
            {
                bool wasPaused = prevPauseStates != null && prevPauseStates.TryGetValue(p.UserData.UID, out var wp) && wp;
                bool nowPaused = p.IsPaused;

                if (!wasPaused && nowPaused)
                {
                    Logger.LogDebug("SetGroupPermissions: pair {uid} became fully paused in group {gid}, invalidating", p.UserData.UID, groupInfo.Group.GID);
                    Mediator.Publish(new PlayerVisibilityMessage(p.Ident, IsVisible: false, Invalidate: true));
                }
                else if ((wasPaused && !nowPaused) || (!nowPaused && filterChanged))
                {
                    CancelPendingOffline(p.UserData.UID);
                    pairsToReapply.Add(p);
                }
            }

            if (pairsToReapply.Count > 0)
            {
                Logger.LogDebug("SetGroupPermissions: queueing {count} pairs for throttled reapplication in group {gid}", pairsToReapply.Count, groupInfo.Group.GID);
                QueueGroupReapplication(pairsToReapply);
            }
        }
        RecreateLazyDebounced();
    }

    internal void SetGroupStatusInfo(GroupPairUserInfoDto dto)
    {
        if (!_allGroups.TryGetValue(dto.Group, out var groupInfo))
        {
            Logger.LogDebug("No group found for {dto}, ignoring group status info update", dto);
            return;
        }
        groupInfo.GroupUserInfo = dto.GroupUserInfo;
        RecreateLazyDebounced();
    }

    internal void SetGroupUserPermissions(GroupPairUserPermissionDto dto)
    {
        if (!_allGroups.TryGetValue(dto.Group, out var groupInfo))
        {
            Logger.LogDebug("No group found for {dto}, ignoring group user permissions update", dto);
            return;
        }
        var pairsInGroup = GroupPairs.TryGetValue(groupInfo, out var pairs) ? pairs : new List<Pair>();
        var prevPermissions = groupInfo.GroupUserPermissions;

        bool pauseChanged = prevPermissions.IsPaused() != dto.GroupPairPermissions.IsPaused();
        bool filterChanged = prevPermissions.IsDisableAnimations() != dto.GroupPairPermissions.IsDisableAnimations()
            || prevPermissions.IsDisableSounds() != dto.GroupPairPermissions.IsDisableSounds()
            || prevPermissions.IsDisableVFX() != dto.GroupPairPermissions.IsDisableVFX();

        Dictionary<string, bool>? prevPauseStates = null;
        if (pauseChanged)
        {
            prevPauseStates = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var p in pairsInGroup)
                prevPauseStates[p.UserData.UID] = p.IsPaused;
        }

        groupInfo.GroupUserPermissions = dto.GroupPairPermissions;

        if (pauseChanged || filterChanged)
        {
            RecreateLazyDebounced();

            var pairsToReapply = new List<Pair>();
            foreach (var p in pairsInGroup)
            {
                bool wasPaused = prevPauseStates != null && prevPauseStates.TryGetValue(p.UserData.UID, out var wp) && wp;
                bool nowPaused = p.IsPaused;

                if (!wasPaused && nowPaused)
                {
                    // Pair est devenu entièrement pausé → invalider
                    Logger.LogDebug("SetGroupUserPermissions: pair {uid} became fully paused in group {gid}, invalidating", p.UserData.UID, groupInfo.Group.GID);
                    Mediator.Publish(new PlayerVisibilityMessage(p.Ident, IsVisible: false, Invalidate: true));
                }
                else if ((wasPaused && !nowPaused) || (!nowPaused && filterChanged))
                {
                    CancelPendingOffline(p.UserData.UID);
                    pairsToReapply.Add(p);
                }
                // else: état global inchangé → pas de redraw
            }

            if (pairsToReapply.Count > 0)
            {
                Logger.LogDebug("SetGroupUserPermissions: queueing {count} pairs for throttled reapplication in group {gid}", pairsToReapply.Count, groupInfo.Group.GID);
                QueueGroupReapplication(pairsToReapply);
            }
        }
        RecreateLazyDebounced();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _dalamudContextMenu.OnMenuOpened -= DalamudContextMenuOnOnOpenGameObjectContextMenu;

        // Nettoyer les CancellationTokenSource pour le batching
        _lazyRecreateDebounceCts?.Cancel();
        _lazyRecreateDebounceCts?.Dispose();
        _groupReapplyCts?.Cancel();
        _groupReapplyCts?.Dispose();

        DisposePairs();
    }

    private void DalamudContextMenuOnOnOpenGameObjectContextMenu(Dalamud.Game.Gui.ContextMenu.IMenuOpenedArgs args)
    {
        if (args.MenuType == Dalamud.Game.Gui.ContextMenu.ContextMenuType.Inventory) return;
        if (!_configurationService.Current.EnableRightClickMenus) return;
        try
        {
            Logger.LogDebug("[ContextMenu] Opened: Type={type}, TargetType={tgtType}", args.MenuType, args.Target.GetType().Name);
        }
        catch { /* logging should never break menu */ }

        TryAddAutoDetectPairRequestItem(args);

        var targetObjectId = args.Target is MenuTargetDefault menuTarget ? (uint)menuTarget.TargetObjectId : 0u;
        var externalHandlesSheets = ExternalPluginHandlesSheetFor(targetObjectId);
        foreach (var pair in _allClientPairs.Where((p => p.Value.IsVisible)))
        {
            pair.Value.AddContextMenu(args, externalHandlesSheets);
        }
    }

    private void TryAddAutoDetectPairRequestItem(IMenuOpenedArgs args)
    {
        var nearbyDiscovery = _nearbyDiscoveryService;
        var requestService = _autoDetectRequestService;
        if (nearbyDiscovery is null || requestService is null) return;
        if (!_configurationService.Current.EnableAutoDetectDiscovery) { Logger.LogDebug("[ContextMenu] Skipped pair request: AutoDetectDiscovery disabled"); return; }
        if (!_configurationService.Current.AllowAutoDetectPairRequests) { Logger.LogDebug("[ContextMenu] Skipped pair request: PairRequests not allowed"); return; }
        if (requestService.IsNearbyHidden) { Logger.LogDebug("[ContextMenu] Skipped pair request: hidden from nearby discovery"); return; }
        if (args.Target is not MenuTargetDefault target) { Logger.LogDebug("[ContextMenu] Skipped pair request: Target not MenuTargetDefault (was {t})", args.Target.GetType().Name); return; }

        uint targetObjectId = (uint)target.TargetObjectId;
        if (targetObjectId == 0 || targetObjectId == uint.MaxValue) { Logger.LogDebug("[ContextMenu] Skipped pair request: invalid targetObjectId={id}", targetObjectId); return; }

        if (_allClientPairs.Any(p => p.Value.GetPlayerCharacterId() == targetObjectId))
        {
            Logger.LogDebug("[ContextMenu] Skipped pair request: target is already a known pair (objId={id})", targetObjectId);
            return;
        }

        if (!_dalamudUtilService.TryGetPlayerCharacterByObjectId(targetObjectId, out var clickedPlayer))
        {
            Logger.LogDebug("[ContextMenu] Skipped pair request: could not resolve player for objId={id}", targetObjectId);
            return;
        }

        var entries = nearbyDiscovery.SnapshotEntries();
        var clickedPlayerName = clickedPlayer.Name;

        static bool NamesEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            return CompareInfo.Compare(left, right, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols) == 0;
        }

        static bool NameMatches(UmbraSync.Services.Mediator.NearbyEntry entry, string clicked) =>
            NamesEqual(entry.DisplayName ?? string.Empty, clicked) ||
            NamesEqual(entry.Name, clicked);

        var nearbyEntry = entries.FirstOrDefault(e =>
            e.IsMatch
            && NameMatches(e, clickedPlayerName)
            && e.WorldId == (ushort)clickedPlayer.HomeWorldId);

        if (nearbyEntry == null)
        {
            Logger.LogDebug("[ContextMenu] No AutoDetect match for the clicked player (entries={cnt})", entries.Count);
            return;
        }

        bool canSendRequest = nearbyEntry.AcceptPairRequests && !string.IsNullOrEmpty(nearbyEntry.Token)
            && !IsAlreadyDirectPaired(nearbyEntry.Uid ?? string.Empty);
        // Même opt-in que la demande : on n'ajoute pas un joueur qui refuse les demandes
        bool canAddPair = nearbyEntry.AcceptPairRequests
            && !string.IsNullOrEmpty(nearbyEntry.Uid)
            && !IsAlreadyDirectPaired(nearbyEntry.Uid);

        if (!canSendRequest && !canAddPair)
        {
            Logger.LogDebug("[ContextMenu] AutoDetect entry is not actionable (Token={hasToken}, Uid={hasUid}, Accepts={accepts})",
                !string.IsNullOrEmpty(nearbyEntry.Token),
                !string.IsNullOrEmpty(nearbyEntry.Uid),
                nearbyEntry.AcceptPairRequests);
            return;
        }

        Logger.LogDebug("[ContextMenu] AutoDetect match found (Uid={uid}, Token={hasToken})",
            nearbyEntry.Uid ?? "<null>", !string.IsNullOrEmpty(nearbyEntry.Token));

        if (canSendRequest)
        {
            args.AddMenuItem(new MenuItem
            {
                Name = Loc.Get("ContextMenu.AutoDetect.SendRequest"),
                PrefixColor = 708,
                PrefixChar = 'U',
                UseDefaultPrefix = false,
                IsEnabled = true,
                IsSubmenu = false,
                IsReturn = false,
                Priority = 1,
                OnClicked = clickedArgs =>
                {
                    _ = requestService.SendRequestAsync(
                        nearbyEntry.Token!,
                        nearbyEntry.Uid,
                        nearbyEntry.DisplayName ?? nearbyEntry.Name);
                }
            });
        }

        if (canAddPair)
        {
            args.AddMenuItem(new MenuItem
            {
                Name = Loc.Get("ContextMenu.AutoDetect.AddPair"),
                PrefixColor = 708,
                PrefixChar = 'U',
                UseDefaultPrefix = false,
                IsEnabled = true,
                IsSubmenu = false,
                IsReturn = false,
                Priority = 0,
                OnClicked = clickedArgs =>
                {
                    // Même chemin que les autres demandes : cooldown, invitation sortante, contrôle du masquage
                    _ = requestService.SendDirectUidRequestAsync(
                        nearbyEntry.Uid!,
                        nearbyEntry.DisplayName ?? nearbyEntry.Name,
                        fromNearby: true);
                }
            });
        }

        Logger.LogDebug("[ContextMenu] Added auto-detect menu (Uid={uid}) Request={reqEnabled} AddPair={addEnabled}",
            nearbyEntry.Uid, canSendRequest, canAddPair);
    }

    private Lazy<List<Pair>> DirectPairsLazy() => new(() => _allClientPairs.Select(k => k.Value)
        .Where(k => k.UserPair != null).ToList());

    private void DisposePairs()
    {
        Logger.LogDebug("Disposing all Pairs");
        foreach (var pending in _pendingOffline)
        {
            pending.Value.Cancel();
            pending.Value.Dispose();
        }
        _pendingOffline.Clear();

        Parallel.ForEach(_allClientPairs, item =>
        {
            item.Value.MarkOffline(wait: false);
        });

        RecreateLazyImmediate(); // Immédiat car nettoyage
    }

    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> GroupPairsLazy()
    {
        return new Lazy<Dictionary<GroupFullInfoDto, List<Pair>>>(() =>
        {
            Dictionary<GroupFullInfoDto, List<Pair>> outDict = new(GroupDtoComparer.Instance);
            foreach (var group in _allGroups)
            {
                outDict[group.Value] = _allClientPairs.Select(p => p.Value).Where(p => p.GroupPair.Any(g => GroupDataComparer.Instance.Equals(group.Key, g.Key.Group))).ToList();
            }
            return outDict;
        });
    }
    
    private void RecreateLazyImmediate()
    {
        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
    }
    
    private void RecreateLazyDebounced()
    {
        if (_bootstrapInProgress)
        {
            // Skip pendant le bootstrap : ApplyBootstrapSnapshot fait un RecreateLazyImmediate à la fin.
            return;
        }

        lock (_lazyRecreateLock)
        {
            _pendingLazyRecreateCount++;

            if (_lazyRecreateScheduled)
            {
                // Un recalcul est déjà programmé
                return;
            }

            _lazyRecreateScheduled = true;
            _lazyRecreateDebounceCts?.Cancel();
            _lazyRecreateDebounceCts?.Dispose();
            _lazyRecreateDebounceCts = new CancellationTokenSource();
            var token = _lazyRecreateDebounceCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(LazyRecreateDebounce, token).ConfigureAwait(false);

                    int coalesced;
                    lock (_lazyRecreateLock)
                    {
                        coalesced = _pendingLazyRecreateCount;
                        _pendingLazyRecreateCount = 0;
                        _lazyRecreateScheduled = false;
                    }

                    RecreateLazyImmediate();
                    Mediator.Publish(new PairListChangedMessage());

                    if (coalesced > 1 && Logger.IsEnabled(LogLevel.Debug))
                    {
                        Logger.LogDebug("RecreateLazy coalesced {count} state changes into single update", coalesced);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Annulé par un nouveau changement
                }
            }, token);
        }
    }
    
    private void QueueGroupReapplication(IEnumerable<Pair> pairs)
    {
        foreach (var pair in pairs)
        {
            if (!pair.IsPaused)
            {
                CancelPendingOffline(pair.UserData.UID);
                _pendingGroupReapplies.Enqueue(pair);
            }
        }

        StartGroupReapplyProcessingIfNeeded();
    }

    private void StartGroupReapplyProcessingIfNeeded()
    {
        lock (_groupReapplyLock)
        {
            if (_groupReapplyProcessing || _pendingGroupReapplies.IsEmpty)
                return;

            _groupReapplyProcessing = true;
            _groupReapplyCts?.Cancel();
            _groupReapplyCts?.Dispose();
            _groupReapplyCts = new CancellationTokenSource();
            var token = _groupReapplyCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessGroupReappliesAsync(token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Error during group reapplication processing");
                }
                finally
                {
                    lock (_groupReapplyLock)
                    {
                        _groupReapplyProcessing = false;
                    }
                }
            }, token);
        }
    }

    private async Task ProcessGroupReappliesAsync(CancellationToken token)
    {
        int processed = 0;
        var batch = new List<Pair>();

        while (!token.IsCancellationRequested && _pendingGroupReapplies.TryDequeue(out var pair))
        {
            // Vérifier que le pair est toujours valide et non-pausé
            if (pair.IsPaused || pair.Handler == null)
                continue;

            batch.Add(pair);

            // Traiter par batch de MaxConcurrentGroupReapplies
            if (batch.Count >= MaxConcurrentGroupReapplies)
            {
                await ProcessBatchAsync(batch, token).ConfigureAwait(false);
                processed += batch.Count;
                batch.Clear();
                await Task.Delay(GroupReapplyThrottleDelay, token).ConfigureAwait(false);
            }
        }

        // Traiter le reste
        if (batch.Count > 0)
        {
            await ProcessBatchAsync(batch, token).ConfigureAwait(false);
            processed += batch.Count;
        }

        if (processed > 0)
            Logger.LogDebug("Processed {count} group reapplications with throttling", processed);
    }

    private async Task ProcessBatchAsync(List<Pair> batch, CancellationToken token)
    {
        var tasks = batch.Select(p => Task.Run(() =>
        {
            try
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.LogDebug("QueuedGroupReapply: triggering reapplication for {uid}", p.UserData.UID);
                p.ApplyLastReceivedData(forced: true);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to reapply data for {uid} during group permission change", p.UserData.UID);
            }
        }, token));

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static readonly CompareInfo CompareInfo = CultureInfo.InvariantCulture.CompareInfo;
}