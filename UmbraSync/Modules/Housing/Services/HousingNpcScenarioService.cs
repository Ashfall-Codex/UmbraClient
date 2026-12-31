using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.Interop.Ipc;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;


public sealed class HousingNpcScenarioService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly HousingNpcScenarioStore _store;
    private readonly DecorNpcStore _decorStore;
    private readonly IpcCallerStagehand _stagehand;
    private readonly NativeNpcSpawner _spawner;
    private readonly LookAtService _lookAt;
    private readonly NpcLiveAppearanceService _liveAppearance;
    private readonly ArrScenarioFileService _arrScenarioFiles;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly NpcPoseCatalog _poseCatalog;
    private readonly HousingLoads _loads;
    private readonly NpcSceneFileResolver _sceneFiles;
    private readonly ApplicationSemaphoreService _applicationLimits;

    public const int MaxActorsForDecor = 64;
    public const string WholeSceneSelection = "*";
    private const int MaxParallelSpawns = 3;
    private const int MaxParallelDespawns = 8;
    private readonly HousingVisitScope _visit = new();
    private TaskCompletionSource _localPassStarted = CompletedPass();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly List<SpawnedNpc> _spawned = new();
    private readonly List<SpawnRun> _activeRuns = new();
    private readonly Dictionary<NpcGroupKey, HousingVisitScope> _groupScopes = new();
    private readonly Dictionary<NpcGroupKey, long> _lostGroups = new();
    private readonly List<SpawnedNpc> _leftBehind = new();
    private bool _groupsStopped;
    private LocationInfo? _currentLocation;
    private uint _currentInteriorTerritoryId;
    private readonly HashSet<string> _reassignHintShown = new(StringComparer.Ordinal);
    private int _nameSeq;
    private Guid _sharedShareId;
    private int _sharedLosses;
    private readonly HashSet<string> _requestedFiles = new(StringComparer.Ordinal);
    private volatile bool _lacksFiles;

    private readonly Dictionary<nint, ActionRuntime> _runtimes = new();
    private readonly Dictionary<nint, Anchor> _anchors = new();
    private readonly HashSet<nint> _movedActors = new();
    // Variante de posture tenue au repos par acteur (0 = pose par défaut du jeu).
    private readonly Dictionary<nint, ushort> _poses = new();
    private readonly System.Diagnostics.Stopwatch _moveClock = System.Diagnostics.Stopwatch.StartNew();
    private float _poseHoldLeft;

    private readonly HousingGroundService _ground;

    private sealed class Anchor
    {
        public System.Numerics.Vector3 Pos;
        public float Rot;
    }

    private const float WalkSpeed = 2.5f;   // y/s
    private const float RunSpeed = 6.3f;    // y/s
    private const float TurnSpeed = 6.3f;   // rad/s
    private const float ArriveEps = 0.05f;
    private const float PostEmotePause = 1f;        // délai par défaut après la fin d'une emote
    private const float DefaultTimelineDuration = 3f; // durée par défaut d'une action Timeline
    private const float SyncTimeoutSeconds = 30f;    // garde-fou de la barrière Sync
    private const float MaxEmoteWaitSeconds = 20f; // garde-fou des émotes sans durée.
    private const float PoseHoldInterval = 0.5f;   // fréquence de reprise des variantes de posture

    private sealed class SpawnRun(NpcGroupKey group, int reserved, CancellationToken token, params CancellationToken[] sources)
    {
        public NpcGroupKey Group { get; } = group;
        public int Reserved { get; set; } = reserved;
        public CancellationToken Token { get; } = token;
        public long StartedAt { get; } = Environment.TickCount64;
        public bool RefusedByLoading { get; set; }
        public bool Cancelled => Token.IsCancellationRequested || Array.Exists(sources, t => t.IsCancellationRequested);

        public void ThrowIfCancelled()
        {
            if (Cancelled) throw new OperationCanceledException(Token);
        }
    }

    private sealed class SpawnedNpc(nint address, int tableIndex, string name, NpcLiveHandle? live, SpawnRun run, string entryId)
    {
        public nint Address { get; } = address;
        public int TableIndex { get; } = tableIndex;
        public string Name { get; } = name;
        public NpcLiveHandle? Live { get; } = live;
        public SpawnRun Run { get; } = run;
        public string EntryId { get; } = entryId;
        public NpcGroupKey Group => Run.Group;
        public ulong LookAtId { get; set; }
    }

    // État d'exécution de la séquence d'actions d'un PNJ (avancée chaque frame).
    private sealed class ActionRuntime
    {
        public NpcAction[] Actions = System.Array.Empty<NpcAction>();
        public string GroupId = string.Empty; // scène d'appartenance (barrière Sync entre PNJ d'une même scène)
        public bool AtSync;                   // en attente à un point de rendez-vous
        public float SyncTimeout;             // garde-fou si un PNJ ne se présente jamais
        public bool Looping = true;
        public float LoopDelay;
        public int Index;
        public bool Finished;

        public float WaitLeft;      // pause générique (Wait, post-emote, délai de boucle, démarrage)
        public int PathIndex;       // point courant d'une action Path
        public bool AwaitingEmote;  // attente de la fin de l'emote courante
        public float EmoteGrace;    // délai min avant de tester IsEmoting
        public ushort CurrentEmote; // emote en cours (pour rejeu si boucle)
        public bool EmoteLoopThis;  // rejouer l'emote courante en boucle
        public bool EmoteStay;      // pose tenue : jouée une fois, jamais relancée
        public ushort HeldEmote;    // pose actuellement tenue (0 = aucune), pour ne pas la rejouer
        public float EmoteDuration; // durée forcée (0 = jusqu'à la fin une fois)
        public float EmoteElapsed;
        public float PoseSuspended; // le temps d'une action Timeline, la variante de pose ne reprend pas la main
    }

    // Génère un nom d'acteur valide et unique à partir d'un compteur.
    private static string MakeNpcName(int seq)
    {
        var sb = new System.Text.StringBuilder("Umbra Npc");
        int n = seq + 1;
        while (n > 0) { n--; sb.Append((char)('a' + (n % 26))); n /= 26; }
        return sb.ToString();
    }

    public HousingNpcScenarioService(ILogger<HousingNpcScenarioService> logger, MareMediator mediator,
        HousingNpcScenarioStore store, DecorNpcStore decorStore, IpcCallerStagehand stagehand, NativeNpcSpawner spawner, LookAtService lookAt,
        NpcLiveAppearanceService liveAppearance, ArrScenarioFileService arrScenarioFiles,
        DalamudUtilService dalamudUtil, NpcPoseCatalog poseCatalog, HousingLoads loads,
        NpcSceneFileResolver sceneFiles, ApplicationSemaphoreService applicationLimits, HousingGroundService ground)
        : base(logger, mediator)
    {
        _store = store;
        _decorStore = decorStore;
        _stagehand = stagehand;
        _spawner = spawner;
        _lookAt = lookAt;
        _liveAppearance = liveAppearance;
        _arrScenarioFiles = arrScenarioFiles;
        _dalamudUtil = dalamudUtil;
        _poseCatalog = poseCatalog;
        _loads = loads;
        _sceneFiles = sceneFiles;
        _applicationLimits = applicationLimits;
        _ground = ground;

        Mediator.Subscribe<HousingPlotEnteredMessage>(this, msg => OnPlaceEntered(msg.LocationInfo));
        Mediator.Subscribe<HousingPlotSettledMessage>(this, msg => OnPlaceSettled(msg.LocationInfo));
        Mediator.Subscribe<HousingPlotLeftMessage>(this, _ => OnPlaceLeft());
        Mediator.Subscribe<OutdoorAreaEnteredMessage>(this, msg => OnPlaceEntered(msg.LocationInfo));
        Mediator.Subscribe<OutdoorAreaSettledMessage>(this, msg => OnPlaceSettled(msg.LocationInfo));
        Mediator.Subscribe<OutdoorAreaLeftMessage>(this, _ => OnPlaceLeft());
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ =>
        {
            _visit.Cancel();
            CancelAllGroups();
            ForgetSpawned();
        });
        Mediator.Subscribe<ConnectedMessage>(this, msg =>
        {
            if (_lacksFiles) _ = RunSafeAsync(RetryMissingFilesAsync, "Nouvelle recherche des mods de PNJ");
        });
        Mediator.Subscribe<HousingNpcWipeMessage>(this, m => { _ = RunSafeAsync(WipeCurrentRoomAsync, "Vidage des PNJ de la pièce"); });
        Mediator.Subscribe<FrameworkUpdateMessage>(this, m => OnFrameworkUpdate());
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _visit.Stop();
        CancelAllGroups(stop: true);
        bool gateHeld = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            gateHeld = await _gate.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token).ConfigureAwait(false);
            await DespawnEverythingInternalAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Despawn des PNJ à l'arrêt incomplet");
        }
        finally
        {
            if (gateHeld) _gate.Release();
        }
    }
    public LocationInfo? CurrentLocation => _currentLocation;

    private void OnPlaceEntered(LocationInfo location)
    {
        _currentLocation = location;
        _visit.Renew();
        _coveredShares = [];
        _showsOwn = null;
        TakeUncoveredShares();
        lock (_requestedFiles) _requestedFiles.Clear();
        Interlocked.Exchange(ref _localPassStarted, NewPass()).TrySetResult();
    }

    private void OnPlaceSettled(LocationInfo location)
    {
        if (_currentLocation != location || _dalamudUtil.IsZoning) return;
        _visit.EnsureActive();
        bool keep = _localPassStarted.Task.IsCompleted || OutdoorAreas.IsOutdoor(location);
        _ = OnEnteredAsync(location, keepShared: keep, onlyIfIncomplete: keep);
    }

    private void OnPlaceLeft()
    {
        _visit.Cancel();
        _localPassStarted.TrySetResult();
        _ = RunSafeAsync(OnLeftAsync, "Retrait des PNJ à la sortie du lieu");
    }

    private bool IsBlockedByDuty(LocationInfo location) => OutdoorAreas.IsOutdoor(location) && _dalamudUtil.IsInDuty;

    private async Task RunSafeAsync(Func<Task> action, string what)
    {
        try { await action().ConfigureAwait(false); }
        catch (Exception ex) { Logger.LogWarning(ex, "{What} : échec", what); }
    }

    private static TaskCompletionSource NewPass() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource CompletedPass()
    {
        var pass = NewPass();
        pass.SetResult();
        return pass;
    }

    private async Task WaitForLocalPassAsync(CancellationToken token)
    {
        try
        {
            await _localPassStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Logger.LogDebug("Scènes locales toujours pas démarrées, la scène partagée n'attend plus");
        }
    }

    private async Task<int> SpawnBatchAsync(IReadOnlyCollection<(HousingNpcEntry Entry, string SceneId)> entries, SpawnRun run,
        IReadOnlyDictionary<string, string> files, HousingLoadTracker.Operation load)
    {
        int placed = 0;
        var options = new ParallelOptions
        {
            CancellationToken = run.Token,
            MaxDegreeOfParallelism = Math.Clamp(_applicationLimits.GetSnapshot().Limit, 1, MaxParallelSpawns),
        };
        await Parallel.ForEachAsync(entries, options, async (item, _) =>
        {
            using var progress = load.BeginItem();
            try
            {
                if (await SpawnEntryInternalAsync(item.Entry, item.SceneId, run, files, progress).ConfigureAwait(false))
                    Interlocked.Increment(ref placed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !run.Cancelled)
            {
                Logger.LogWarning(ex, "PNJ {EntryId} non créé, les autres continuent", item.Entry.Id);
            }
        }).ConfigureAwait(false);
        return placed;
    }

    private async Task SpawnSingleAsync(HousingNpcEntry entry, string sceneId)
    {
        var run = new SpawnRun(NpcGroupKey.HousingLocal, 1, _visit.Token);
        Reserve(run);
        try { await SpawnEntryInternalAsync(entry, sceneId, run, files: null).ConfigureAwait(false); }
        finally { ReleaseRun(run); }
    }

    private Task ShowAddedEntryAsync(HousingNpcEntry entry, string sceneId)
    {
        LastAddedEntryId = entry.Id;
        return PlaceEntryAsync(entry, sceneId);
    }

    private async Task PlaceEntryAsync(HousingNpcEntry entry, string sceneId, bool onlyIfShown = false)
    {
        bool isDecor = IsDecorScene(sceneId);
        var key = isDecor ? NpcGroupKey.ForPreview(sceneId) : NpcGroupKey.HousingLocal;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (entry.IsOff || IsPlaced(key, entry.Id)) return;

            if (!isDecor)
            {
                if (IsHiddenByPlace(sceneId)) return;
                if (onlyIfShown && (_currentLocation is not { } location || FindShownScene(location, sceneId)?.ShownEntries.Contains(entry) != true)) return;
                await SpawnSingleAsync(entry, sceneId).ConfigureAwait(false);
                if (HasOwnShownChanged(ScenesForCurrentRoom())) Mediator.Publish(new HousingScenarioSyncPreferenceChangedMessage());
                return;
            }

            if (TryGetIdlePreview(sceneId, out var token))
            {
                await SpawnInPreviewAsync(entry, sceneId, token).ConfigureAwait(false);
                return;
            }
        }
        finally { _gate.Release(); }

        await RefreshWantedPreviewAsync(sceneId).ConfigureAwait(false);
    }

    private bool IsPlaced(NpcGroupKey key, string entryId)
    {
        lock (_stateLock) return _spawned.Exists(n => n.Group == key && string.Equals(n.EntryId, entryId, StringComparison.Ordinal));
    }

    private async Task SpawnInPreviewAsync(HousingNpcEntry entry, string sceneId, CancellationToken token)
    {
        var run = new SpawnRun(NpcGroupKey.ForPreview(sceneId), 1, token);
        if (!TryReserve(run))
        {
            NotifyPreviewLimit();
            return;
        }

        try
        {
            await SpawnEntryInternalAsync(entry, sceneId, run, files: null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.Cancelled)
        {
            Logger.LogDebug("Aperçu du décor retiré pendant l'ajout d'un PNJ");
        }
        finally { ReleaseRun(run); }
    }

    private bool TryGetIdlePreview(string sceneId, out CancellationToken token)
    {
        var key = NpcGroupKey.ForPreview(sceneId);
        lock (_stateLock)
        {
            token = _groupScopes.TryGetValue(key, out var scope) ? scope.Token : CancellationToken.None;
            return scope != null && !_activeRuns.Exists(r => r.Group == key) && _spawned.Exists(n => n.Group == key);
        }
    }

    private void NotifyPreviewLimit()
        => Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"),
            string.Format(Loc.Get("DecorNpc.Notif.LimitReached"), MaxActorsForDecor), NotificationType.Warning));

    private void Reserve(SpawnRun run)
    {
        lock (_stateLock) _activeRuns.Add(run);
    }

    private bool TryReserve(SpawnRun run)
    {
        lock (_stateLock)
        {
            int others = _spawned.Count + _activeRuns.Where(r => r.Group != run.Group).Sum(r => r.Reserved);
            if (!run.Group.IsHousing && others + run.Reserved > MaxActorsForDecor) return false;
            _activeRuns.Add(run);
            return true;
        }
    }

    public bool HasRoomFor(NpcGroupKey key, int count)
    {
        lock (_stateLock)
        {
            int others = _spawned.Count(n => n.Group != key) + _activeRuns.Where(r => r.Group != key).Sum(r => r.Reserved);
            return key.IsHousing || others + count <= MaxActorsForDecor;
        }
    }

    private void ReleaseRun(SpawnRun run)
    {
        lock (_stateLock) _activeRuns.Remove(run);
    }

    private CancellationToken BeginGroup(NpcGroupKey key)
    {
        lock (_stateLock)
        {
            if (_groupScopes.Remove(key, out var previous)) previous.Cancel();
            _lostGroups.Remove(key);
            var scope = new HousingVisitScope();
            if (_groupsStopped) scope.Stop();
            else _groupScopes[key] = scope;
            return scope.Token;
        }
    }

    public void CancelGroup(NpcGroupKey key)
    {
        lock (_stateLock)
        {
            if (_groupScopes.Remove(key, out var scope)) scope.Cancel();
            _lostGroups.Remove(key);
        }
    }

    private bool EndGroup(NpcGroupKey key, CancellationToken token)
    {
        lock (_stateLock)
        {
            if (!_groupScopes.TryGetValue(key, out var scope) || scope.Token != token) return false;
            _groupScopes.Remove(key);
            _lostGroups.Remove(key);
            scope.Cancel();
            return true;
        }
    }

    private void CancelAllGroups(bool stop = false)
    {
        lock (_stateLock)
        {
            if (stop) _groupsStopped = true;
            foreach (var scope in _groupScopes.Values) scope.Cancel();
            _groupScopes.Clear();
            _lostGroups.Clear();
        }
    }

    private bool WasCutByLoading(int placed, int expected, SpawnRun run)
        => placed < expected && (run.RefusedByLoading || _dalamudUtil.LastAwayTick >= run.StartedAt);

    private void MarkLost(SpawnRun run)
    {
        if (run.Group == NpcGroupKey.HousingShared) Interlocked.Increment(ref _sharedLosses);
        lock (_stateLock)
        {
            if (!run.Group.IsHousing && !run.Cancelled && _groupScopes.ContainsKey(run.Group)) _lostGroups[run.Group] = run.StartedAt;
        }
    }

    public bool NeedsRepair(NpcGroupKey key)
    {
        lock (_stateLock)
        {
            return _lostGroups.TryGetValue(key, out long startedAt)
                && DecorNpcPolicy.CanRepair(Environment.TickCount64, startedAt, _dalamudUtil.LastAwayTick);
        }
    }

    public bool HasGroupsToRepair
    {
        get
        {
            lock (_stateLock) return _lostGroups.Count > 0 && _lostGroups.Keys.Any(NeedsRepair);
        }
    }

    public int SpawnedTotal
    {
        get
        {
            lock (_stateLock) return _spawned.Count;
        }
    }

    public int CountInGroup(NpcGroupKey key)
    {
        lock (_stateLock) return _spawned.Count(s => s.Group == key);
    }

    public IReadOnlySet<string> PreviewedScenes
    {
        get
        {
            lock (_stateLock)
            {
                return _groupScopes.Keys.Concat(_spawned.Select(n => n.Group))
                    .Where(g => g.Kind == NpcGroupKind.DecorPreview)
                    .Select(g => g.Id)
                    .ToHashSet(StringComparer.Ordinal);
            }
        }
    }

    public IReadOnlySet<string> LivePreviews
    {
        get
        {
            lock (_stateLock)
            {
                return _groupScopes.Keys
                    .Where(g => g.Kind == NpcGroupKind.DecorPreview && !NeedsRepair(g))
                    .Select(g => g.Id)
                    .ToHashSet(StringComparer.Ordinal);
            }
        }
    }

    private static bool IsEditable(NpcGroupKey group)
        => group.Kind is NpcGroupKind.HousingLocal or NpcGroupKind.DecorPreview;

    private SpawnedNpc? FindForEditing(string entryId)
        => _spawned.Find(s => IsEditable(s.Group) && string.Equals(s.EntryId, entryId, StringComparison.Ordinal))
            ?? _spawned.Find(s => s.Group == NpcGroupKey.HousingShared && string.Equals(s.EntryId, entryId, StringComparison.Ordinal));

    private static string SyncGroupId(NpcGroupKey group, string sceneId)
        => $"{group.Kind}:{group.Id}:{sceneId}";

    /// <summary>Plan intérieur du logement courant (0 si inconnu / hors housing).</summary>
    public uint CurrentInteriorTerritoryId => _currentInteriorTerritoryId;

    public string SelectedEntryId { get; set; } = string.Empty;
    public bool IsEditorOpen { get; set; }
    public int SaveCount => _store.SaveCount;
    public int PlacementCount { get; private set; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _previewCounts = new(StringComparer.Ordinal);
    public int PreviewCountOf(string sceneId) => _previewCounts.GetValueOrDefault(sceneId);
    public string LastAddedEntryId { get; private set; } = string.Empty;

    public nint TryGetSpawnedAddress(string entryId)
    {
        lock (_stateLock)
            return FindForEditing(entryId)?.Address ?? nint.Zero;
    }
    
    public void SetEntryTransformLive(string sceneId, string entryId, System.Numerics.Vector3 position, float rotation)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null) return;
        if (_store.GetScene(sceneId) is { LinkedShareIsDelegated: false } && _ground.Refuses(new(entry.X, entry.Y, entry.Z), position)) return;
        entry.X = position.X;
        entry.Y = position.Y;
        entry.Z = position.Z;
        entry.Rotation = rotation;

        var addr = TryGetSpawnedAddress(entryId);
        if (addr != nint.Zero) Move(addr, position, rotation);
    }

    public void MoveSceneLive(string sceneId, System.Numerics.Vector3 delta, float yaw)
    {
        if (!StageNpcTransform.IsFinite(delta) || !float.IsFinite(yaw)) return;
        var scene = FindScene(sceneId);
        if (scene == null || scene.Entries.Count == 0) return;

        var pivot = StageNpcTransform.Center(scene.Entries);
        StageNpcTransform.MoveAll(scene.Entries, pivot, delta, yaw);

        var group = IsDecorScene(sceneId) ? NpcGroupKey.ForPreview(sceneId) : NpcGroupKey.HousingLocal;
        var moved = scene.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var rotation = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY, yaw);
        lock (_stateLock)
        {
            foreach (var npc in _spawned.Where(n => n.Group == group && moved.Contains(n.EntryId)))
            {
                if (!_anchors.TryGetValue(npc.Address, out var anchor)) continue;
                anchor.Pos = pivot + delta + System.Numerics.Vector3.Transform(anchor.Pos - pivot, rotation);
                anchor.Rot = WrapAngle(anchor.Rot + yaw);
                _movedActors.Add(npc.Address);
            }
        }
    }

    // Déplace un acteur ET mémorise sa position voulue, pour la ré-imposer chaque frame (anti-gravité).
    private void Move(nint addr, System.Numerics.Vector3 position, float rotation)
    {
        lock (_stateLock)
        {
            if (_anchors.TryGetValue(addr, out var a)) { a.Pos = position; a.Rot = rotation; }
        }
        NativeNpcSpawner.SetTransform(addr, position, rotation);
    }

    public bool IsOffOwnGround(HousingNpcScenario? scene = null)
        => PublishedSpotsOf(scene) is not { } published ? _ground.IsOffOwnGround() : published.Count > 0 && _ground.IsOffGroundOf(published, ShareIdOf(scene));

    public string PlacementHintFor(HousingNpcScenario? scene) => PublishedSpotsOf(scene) is { } published ? _ground.PlacementHintFor(published, ShareIdOf(scene)) : HousingGroundService.PlacementHint;

    private static Guid ShareIdOf(HousingNpcScenario? scene) => scene == null ? Guid.Empty : PlaceImportPolicy.LinkedShareOf(scene) ?? Guid.Empty;

    private static List<System.Numerics.Vector3>? PublishedSpotsOf(HousingNpcScenario? scene)
        => scene != null && PlaceImportPolicy.LinkedShareOf(scene) != null ? [.. scene.SnapshotEntries().SelectMany(StageNpcTransform.Route)] : null;

    public string? ToleratedNotice() => _ground.ToleratedNotice();

    private async Task<bool> IsRefusedByGroundAsync(HousingNpcScenario? scene)
    {
        if (scene?.LinkedShareIsDelegated == true || !await _dalamudUtil.RunOnFrameworkThread(() => IsOffOwnGround(scene)).ConfigureAwait(false)) return false;
        Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"),
            await _dalamudUtil.RunOnFrameworkThread(() => PlacementHintFor(scene)).ConfigureAwait(false), NotificationType.Error));
        return true;
    }

    public List<HousingNpcScenario> ScenesForCurrentRoom()
        => _currentLocation is { } loc ? _store.ScenesForLocation(loc) : new();
    
    public async Task UseAccountAsync(string scope)
    {
        if (scope.Length == 0 || string.Equals(_accountScope, scope, StringComparison.Ordinal)) return;
        _accountScope = scope;
        if (!_localPassStarted.Task.IsCompleted || _dalamudUtil.IsZoning || !ScenesForCurrentRoom().Exists(s => s.LinkedShareIsDelegated && s.Enabled)) return;

        var formerlyCovered = _coveredShares;
        _coveredShares = [];
        TakeUncoveredShares();
        await RefreshLocalScenesAsync().ConfigureAwait(false);
        if (!formerlyCovered.IsSubsetOf(_coveredShares)) Mediator.Publish(new HousingScenarioSyncPreferenceChangedMessage());
    }

    public HousingNpcScenario? FindEditingCopyHere(Guid shareId)
        => ScenesForCurrentRoom().Find(s => LocalSharePolicy.IsEditingCopy(s, shareId, _accountScope));

    public bool IsCoveredByCopy(Guid shareId)
        => _coveredShares.Contains(shareId.ToString("N")) || LocalSharePolicy.ReplacesShared(LocalSharePolicy.ShownHere(ScenesForCurrentRoom(), _accountScope), shareId);

    public IReadOnlyList<System.Numerics.Vector3>? CopySpotsOf(Guid shareId)
        => LocalSharePolicy.ShownHere(ScenesForCurrentRoom(), _accountScope).Find(s => LocalSharePolicy.ReplacesShared([s], shareId)) is { } copy && copy.ShownEntries.Any()
            ? [.. copy.ShownEntries.SelectMany(StageNpcTransform.Positions)] : null;

    public Task ShowEditingCopyAsync(HousingNpcScenario copy)
    {
        bool isChanged = !copy.Enabled || !_coveredShares.Contains(copy.LinkedShareId) || copy.Entries.Exists(e => !e.IsOff && !IsPlaced(NpcGroupKey.HousingLocal, e.Id));
        foreach (var other in EditingCopiesHere().Where(s => s.Enabled && !ReferenceEquals(s, copy)))
        {
            other.Enabled = false;
            isChanged = true;
        }
        copy.Enabled = true;
        _coveredShares = _coveredShares.Contains(copy.LinkedShareId) ? [copy.LinkedShareId] : [];
        return isChanged ? PersistAndRefreshAsync() : Task.CompletedTask;
    }

    public Task HideEditingCopiesAsync(Guid? shareId = null)
    {
        bool isChanged = shareId is { } id ? _coveredShares.Contains(id.ToString("N")) : _coveredShares.Count > 0;
        foreach (var copy in EditingCopiesHere().Where(s => s.Enabled && (shareId is not { } only || LocalSharePolicy.ReplacesShared([s], only))))
        {
            copy.Enabled = false;
            isChanged = true;
        }
        if (shareId == null) _coveredShares = [];
        return isChanged ? PersistAndRefreshAsync() : Task.CompletedTask;
    }

    public IReadOnlySet<string> TakeUncoveredShares() => Interlocked.Exchange(ref _uncoveredShares, []);

    private IEnumerable<HousingNpcScenario> EditingCopiesHere()
        => ScenesForCurrentRoom().Where(s => s.LinkedShareIsDelegated && s.LinkedShareId.Length > 0 && LocalSharePolicy.IsForAccount(s, _accountScope));

    public (int Total, int Shared) SpawnedCounts
    {
        get
        {
            lock (_stateLock)
                return (_spawned.Count(s => s.Group.IsHousing), _spawned.Count(s => s.Group == NpcGroupKey.HousingShared));
        }
    }
    public async Task DespawnVisibleAsync()
    {
        _isClearedByPlayer = true;
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DespawnHousingInternalAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    
    public HousingNpcScenario? AdoptSharedSceneForEditing(HousingNpcScenario scene, Guid shareId, string description, int sourceRevision)
    {
        if (_currentLocation is not { } loc) return null;

        var title = string.IsNullOrWhiteSpace(description)
            ? Loc.Get("HousingNpc.Editor.DelegatedSceneTitle")
            : description;

        var adopted = _store.AdoptSharedScene(scene, shareId, loc, _currentInteriorTerritoryId, title, sourceRevision);
        Logger.LogInformation("Scène déléguée {ShareId} adoptée localement pour édition ({Count} PNJ)", shareId, adopted.Entries.Count);
        return adopted;
    }
    
    public HousingScenarioEntryDto? FindOwnToShow(IEnumerable<HousingScenarioEntryDto> own, LocationInfo location)
        => LocalSharePolicy.OwnToShow(own, s => s.Id, s => s.CreatedUtc, _store.AllScenes(), _store.ScenesForLocation(location));

    public List<HousingNpcScenario> OwnTurnedOnAt(LocationInfo location, string? exceptSceneId = null, bool includeHidden = false)
        => LocalSharePolicy.OwnTurnedOn(_store.ScenesForLocation(location), exceptSceneId, includeHidden);

    public Task ShowOnlyAsync(string sceneId)
    {
        if (_store.GetScene(sceneId) is not { } scene) return Task.CompletedTask;
        var location = new LocationInfo
        {
            ServerId = scene.ServerId,
            TerritoryId = scene.TerritoryId,
            WardId = scene.WardId,
            HouseId = scene.HouseId,
            DivisionId = scene.DivisionId,
            RoomId = scene.RoomId,
        };
        foreach (var other in OwnTurnedOnAt(location, sceneId)) other.Enabled = false;
        scene.Enabled = true;
        return PersistAndRefreshAsync();
    }

    public HousingNpcScenario? AdoptOwnScene(HousingNpcScenario scene, HousingScenarioEntryDto share, bool isHidden)
        => _store.AdoptOwnScene(scene, share.Id, share.Location, share.Description, share.ContentRevision, share.PlaceId, isHidden);

    public void RelinkMovedScene(HousingNpcScenario scene, HousingScenarioEntryDto share, HousingScenarioEntryDto former)
        => _store.RelinkOwnScene(scene, share.Id, share.Location, share.ContentRevision, share.PlaceId, (former.Id, former.ContentRevision));

    public Guid? LinkedShareOf(string sceneId)
        => _store.GetScene(sceneId) is { LinkedShareIsDelegated: false } scene && Guid.TryParseExact(scene.LinkedShareId, "N", out var shareId) ? shareId : null;

    public bool KeepBackup(string sceneId, HousingNpcScenario online, bool losesOriginals = false)
        => _store.KeepBackup(sceneId, online, title =>
        {
            string date = DateTime.Now.ToString("d", Loc.CurrentCulture);
            int room = MaxTitleLength - Loc.Get("HousingNpc.BackupTitle", string.Empty, date).Length;
            return Loc.Get("HousingNpc.BackupTitle", title.Length > room ? title[..Math.Max(room, 0)] : title, date);
        }, losesOriginals);

    public async Task<bool> ReplaceSceneContentAsync(string sceneId, HousingNpcScenario online, int revision)
    {
        if (!_store.ReplaceContent(sceneId, online, revision)) return false;
        await RefreshLocalScenesAsync().ConfigureAwait(false);
        return true;
    }

    public HousingNpcScenario? FindOwnScene(Guid shareId)
        => _store.AllScenes().Find(s => !s.LinkedShareIsDelegated && PlaceImportPolicy.LinkedShareOf(s) == shareId);

    public HousingNpcScenario? FindSessionScene(string sceneId, Guid shareId)
        => _store.GetScene(sceneId) is { } scene && PlaceImportPolicy.LinkedShareOf(scene) == shareId ? scene : null;

    public (List<HousingNpcEntry> Entries, bool IsChanged)? StartSession(string sceneId, IReadOnlyList<HousingNpcEntry> online, (HousingNpcScenario Scene, int Revision, string Title)? replacement)
        => _store.StartSession(sceneId, online, replacement);

    public (List<HousingNpcEntry> LocalBase, NpcSceneChanges Changes)? ApplySession(string sceneId, Guid shareId, NpcExchange exchange, HousingNpcScenario online, int revision,
        IReadOnlyList<HousingNpcEntry> localBase, IReadOnlyList<HousingNpcEntry> known)
        => _store.ApplySession(sceneId, shareId, exchange, online, revision, localBase, known);

    public async Task ShowSessionChangesAsync(string sceneId, NpcSceneChanges changes)
    {
        if (_currentLocation is not { } location || _dalamudUtil.IsZoning || FindShownScene(location, sceneId) is not { } scene) return;

        changes = new NpcSceneChanges([.. changes.Added.Where(e => !e.IsOff), .. changes.Changed.Where(c => (c.Parts & NpcParts.Switch) != NpcParts.None && !c.Entry.IsOff).Select(c => c.Entry)],
            [.. changes.Removed, .. changes.Changed.Where(c => (c.Parts & NpcParts.Switch) != NpcParts.None && c.Entry.IsOff).Select(c => c.Entry.Id)],
            [.. changes.Changed.Where(c => (c.Parts & NpcParts.Switch) == NpcParts.None && !c.Entry.IsOff)]);
        bool isCleared = _isClearedByPlayer;
        if (isCleared) changes = new NpcSceneChanges([], changes.Removed, [.. changes.Changed.Where(c => IsPlaced(NpcGroupKey.HousingLocal, c.Entry.Id))]);
        if (changes.IsEmpty) return;

        var redrawn = changes.Changed.Where(c => (c.Parts & ~(NpcParts.Name | NpcParts.Spot)) != NpcParts.None || c.Entry.Actions.Count > 0).ToList();
        int replaced = redrawn.Count + changes.Added.Count;
        bool isWholeScene = !isCleared && (replaced > MaxSessionRedraws || CountInGroup(NpcGroupKey.HousingLocal) == 0
            || (replaced + changes.Removed.Count > 0 && !scene.AllowsSingleNpcRefresh(shownWhileOff: false)));
        if (isWholeScene)
        {
            await RefreshLocalScenesAsync().ConfigureAwait(false);
            return;
        }

        var token = _visit.Token;
        var moved = changes.Changed.Where(c => !redrawn.Contains(c)).Select(c => c.Entry).ToList();
        if (moved.Count > 0)
        {
            await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                foreach (var entry in moved)
                {
                    nint address = TryGetSpawnedAddress(entry.Id);
                    if (address != nint.Zero) Move(address, new System.Numerics.Vector3(entry.X, entry.Y, entry.Z), entry.Rotation);
                }
            }).ConfigureAwait(false);
        }

        List<HousingNpcEntry> dressed = [.. changes.Added, .. redrawn.Where(c => (c.Parts & NpcParts.Mods) != NpcParts.None).Select(c => c.Entry)];
        var lacking = await FindLackingFilesAsync(location, dressed, token).ConfigureAwait(false);
        var waiting = redrawn.Select(c => c.Entry).Where(lacking.Contains).ToHashSet();
        await PlaceReceivedAsync(location, sceneId, changes.Removed, [.. changes.Added, .. redrawn.Select(c => c.Entry).Where(e => !waiting.Contains(e))], token).ConfigureAwait(false);
        if (lacking.Count > 0) _ = RunSafeAsync(() => DressReceivedAsync(location, sceneId, lacking, token), "Mods des PNJ reçus");
    }

    private HousingNpcScenario? FindShownScene(LocationInfo location, string sceneId)
        => IsBlockedByDuty(location) ? null
            : LocalSharePolicy.ShownHere(_store.ScenesForLocation(location), _accountScope).Find(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal));

    private async Task<List<HousingNpcEntry>> FindLackingFilesAsync(LocationInfo location, List<HousingNpcEntry> entries, CancellationToken token)
    {
        var wanted = NpcSceneFileResolver.CollectFiles(entries).Keys;
        if (wanted.Count == 0) return [];
        using var load = _loads.Npc.Begin(HousingLoadPhase.CheckingFiles, outdoor: OutdoorAreas.IsOutdoor(location));
        var files = await _sceneFiles.ResolveAsync(wanted, load, token).ConfigureAwait(false);
        load.Complete();
        return entries.FindAll(e => NpcSceneFileResolver.CollectFiles([e]).Keys.Any(h => !files.ContainsKey(h)));
    }

    private async Task PlaceReceivedAsync(LocationInfo location, string sceneId, IReadOnlyList<string> removed, IReadOnlyList<HousingNpcEntry> entries, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_currentLocation != location) return;
            if (removed.Count > 0)
            {
                var gone = removed.ToHashSet(StringComparer.Ordinal);
                if (FindShownScene(location, sceneId) is { } shown) gone.ExceptWith(shown.ShownEntries.Select(e => e.Id));
                await DespawnAsync(Detach(n => n.Group == NpcGroupKey.HousingLocal && gone.Contains(n.EntryId))).ConfigureAwait(false);
            }
            foreach (var entry in entries)
            {
                bool isPlaced = IsPlaced(NpcGroupKey.HousingLocal, entry.Id);
                if ((_isClearedByPlayer && !isPlaced) || FindShownScene(location, sceneId)?.ShownEntries.Contains(entry) != true) continue;
                if (isPlaced) await RespawnEntryInternalAsync(entry, sceneId).ConfigureAwait(false);
                else await SpawnSingleAsync(entry, sceneId).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task DressReceivedAsync(LocationInfo location, string sceneId, List<HousingNpcEntry> entries, CancellationToken token)
    {
        try
        {
            using var load = _loads.Npc.Begin(HousingLoadPhase.CheckingFiles, outdoor: OutdoorAreas.IsOutdoor(location));
            await _sceneFiles.ResolveOrDownloadAsync("HousingNpcSession", entries, load, token).ConfigureAwait(false);
            load.Complete();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Mods des PNJ reçus : téléchargement en échec");
        }
        if (token.IsCancellationRequested || FindShownScene(location, sceneId) is not { } scene) return;
        if (_isClearedByPlayer || scene.AllowsSingleNpcRefresh(shownWhileOff: false)) await PlaceReceivedAsync(location, sceneId, [], entries, token).ConfigureAwait(false);
        else await RefreshLocalScenesAsync().ConfigureAwait(false);
    }

    public async Task SetAllScenesEnabledAsync(bool enabled)
    {
        if (_currentLocation is not { } loc) return;

        var scenes = _store.ScenesForLocation(loc);
        bool changed = false;
        foreach (var scene in scenes.Where(s => s.Enabled != enabled))
        {
            scene.Enabled = enabled;
            changed = true;
        }

        if (!changed) return;

        _store.SaveChanges();
        await RefreshLocalScenesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Scènes rattachées à un autre logement. Un déménagement ne détruit rien : les scènes restent
    /// dans le fichier, seule la clé de localisation ne correspond plus. Elles sont récupérables via
    /// <see cref="ReassignSceneToCurrentAsync"/>.
    /// </summary>
    public List<HousingNpcScenario> RevokedWorkingCopies(IReadOnlySet<string> stillGranted, string scope)
    {
        var copies = _store.AllScenes().FindAll(s => s.LinkedShareIsDelegated && !string.IsNullOrEmpty(s.LinkedShareId));
        var unassigned = copies.FindAll(s => s.LinkedShareScope == null && stillGranted.Contains(s.LinkedShareId));
        foreach (var copy in unassigned) copy.LinkedShareScope = scope;
        if (unassigned.Count > 0) _store.SaveChanges();
        return copies.FindAll(s => LocalSharePolicy.IsRevoked(s, stillGranted, scope));
    }

    public List<HousingNpcScenario> OrphanScenes()
        => (_currentLocation is { } loc ? _store.ScenesNotAtLocation(loc) : _store.AllScenes())
            .FindAll(s => s.HouseId != 0 && !(s.LinkedShareIsDelegated && s.LinkedShareId.Length > 0));

    /// <summary>
    /// true si la scène a été créée dans un intérieur de même plan que le logement courant : les
    /// coordonnées des PNJ y restent valides. false si le plan diffère, null si l'origine est inconnue.
    /// </summary>
    public bool? IsLayoutCompatible(HousingNpcScenario scene)
    {
        if (scene.InteriorTerritoryId == 0 || _currentInteriorTerritoryId == 0) return null;
        return scene.InteriorTerritoryId == _currentInteriorTerritoryId;
    }

    /// <summary>Ré-attribue une scène au logement courant (déménagement).</summary>
    public async Task<bool> ReassignSceneToCurrentAsync(string sceneId)
    {
        if (_currentLocation is not { HouseId: not 0 } loc)
        {
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedHousing"), NotificationType.Error));
            return false;
        }

        if (!_store.ReassignScene(sceneId, loc, _currentInteriorTerritoryId)) return false;

        Logger.LogInformation("Scène {SceneId} ré-attribuée au logement courant {Server}:{Territory}:{Ward}:{House}:{Division}:{Room}",
            sceneId, loc.ServerId, loc.TerritoryId, loc.WardId, loc.HouseId, loc.DivisionId, loc.RoomId);

        await RefreshLocalScenesAsync().ConfigureAwait(false);
        Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.SceneReassigned"), NotificationType.Info));
        return true;
    }

    private volatile HashSet<string> _coveredShares = [];
    private bool? _showsOwn;
    private const int MaxTitleLength = 64;
    private const int MaxSessionRedraws = 4;
    private volatile bool _isClearedByPlayer;

    private bool HasOwnShownChanged(List<HousingNpcScenario> here)
    {
        bool showsOwn = LocalSharePolicy.OwnTurnedOn(here).Count > 0;
        bool hasChanged = _showsOwn is { } shown && shown != showsOwn;
        _showsOwn = showsOwn;
        return hasChanged;
    }
    private HashSet<string> _uncoveredShares = [];
    private volatile string _accountScope = string.Empty;

    private Guid SharedShareId
    {
        get
        {
            lock (_stateLock) return _sharedShareId;
        }
    }

    public Task RefreshLocalScenesAsync()
        => _currentLocation is { } loc ? OnEnteredAsync(loc, keepShared: true) : Task.CompletedTask;

    public async Task<string?> CreateSceneAsync(string title, Action<string>? onCreated = null)
    {
        if (_currentLocation is not { } loc) return null;
        var scene = _store.CreateScene(loc, title, _currentInteriorTerritoryId);
        onCreated?.Invoke(scene.Id);
        await RefreshLocalScenesAsync().ConfigureAwait(false);
        return scene.Id;
    }

    public async Task RemoveSceneAsync(string sceneId)
    {
        if (IsDecorScene(sceneId))
        {
            NotifyDecorChanged(sceneId);
            _decorStore.Remove(sceneId);
            await RemovePreviewAsync(sceneId).ConfigureAwait(false);
            return;
        }

        bool isPublished = LinkedShareOf(sceneId) != null;
        _store.RemoveScene(sceneId);
        await RefreshLocalScenesAsync().ConfigureAwait(false);
        if (isPublished) Mediator.Publish(new HousingScenarioSyncPreferenceChangedMessage());
    }

    public async Task RemoveEntryAsync(string sceneId, string entryId)
    {
        if (IsDecorScene(sceneId))
        {
            _decorStore.RemoveEntry(sceneId, entryId);
            NotifyDecorChanged(sceneId);
            await HideEntryAsync(sceneId, entryId).ConfigureAwait(false);
            return;
        }

        _store.RemoveEntry(sceneId, entryId);
        await RefreshLocalScenesAsync().ConfigureAwait(false);
    }

    public async Task SetEntryShownAsync(string sceneId, string entryId, bool isShown)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null || entry.IsOff != isShown) return;

        bool isWholeScene = FindScene(sceneId)?.AllowsSingleNpcRefresh(shownWhileOff: true) != true;
        entry.IsOff = !isShown;
        isWholeScene |= FindScene(sceneId)?.AllowsSingleNpcRefresh(shownWhileOff: true) != true;
        PersistScene(sceneId);
        bool isDecor = IsDecorScene(sceneId);
        bool isSceneShown = isDecor || (_currentLocation is { } location && FindShownScene(location, sceneId) != null);
        if (!isSceneShown || (!isDecor && !isShown && _isClearedByPlayer))
        {
            if (!isShown) await HideEntryAsync(sceneId, entryId).ConfigureAwait(false);
            return;
        }

        bool isLacking = isShown && NpcSceneFileResolver.CollectFiles([entry]).Count > 0 && !isDecor
            && _currentLocation is { } here && (await FindLackingFilesAsync(here, [entry], _visit.Token).ConfigureAwait(false)).Count > 0;
        if (FindEntry(sceneId, entryId) != entry) return;
        if (isWholeScene || isLacking) await RefreshSceneAsync(sceneId).ConfigureAwait(false);
        else if (isShown) await PlaceEntryAsync(entry, sceneId, onlyIfShown: true).ConfigureAwait(false);
        else await HideEntryAsync(sceneId, entryId).ConfigureAwait(false);
    }

    private async Task HideEntryAsync(string sceneId, string entryId)
    {
        bool isDecor = IsDecorScene(sceneId);
        var key = isDecor ? NpcGroupKey.ForPreview(sceneId) : NpcGroupKey.HousingLocal;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (FindEntry(sceneId, entryId) is { IsOff: false }) return;
            if (!isDecor || TryGetIdlePreview(sceneId, out _))
            {
                await DespawnAsync(Detach(n => n.Group == key && string.Equals(n.EntryId, entryId, StringComparison.Ordinal))).ConfigureAwait(false);
                return;
            }
        }
        finally { _gate.Release(); }

        await RefreshWantedPreviewAsync(sceneId).ConfigureAwait(false);
    }

    public async Task MoveEntryToPlayerAsync(string sceneId, string entryId)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null || !await CanEditHereAsync(sceneId).ConfigureAwait(false)) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        var (position, rotation) = transform.Value;
        entry.X = position.X;
        entry.Y = position.Y;
        entry.Z = position.Z;
        entry.Rotation = rotation;
        await PersistAndRespawnAsync(entry, sceneId).ConfigureAwait(false);
    }

    private async Task PersistAndRespawnAsync(HousingNpcEntry entry, string sceneId)
    {
        PersistScene(sceneId);
        if (entry.IsOff) return;
        if (!CanRespawnAlone(entry, sceneId) || !await TryRespawnShownAsync(entry, sceneId).ConfigureAwait(false))
            await RefreshSceneAsync(sceneId).ConfigureAwait(false);
    }

    private bool CanRespawnAlone(HousingNpcEntry entry, string sceneId)
        => FindScene(sceneId)?.AllowsSingleNpcRefresh(IsDecorScene(sceneId) || !IsPlaced(NpcGroupKey.HousingLocal, entry.Id)) == true;

    public async Task PersistAndRefreshAsync()
    {
        _store.SaveChanges();
        await RefreshLocalScenesAsync().ConfigureAwait(false);
    }

    public async Task PersistAndRefreshAsync(string sceneId, bool changed = true)
    {
        PersistScene(sceneId, changed);
        await RefreshSceneAsync(sceneId).ConfigureAwait(false);
    }

    private Task RefreshSceneAsync(string sceneId)
        => IsDecorScene(sceneId) ? RefreshWantedPreviewAsync(sceneId) : RefreshLocalScenesAsync();

    public void PersistScenes() => _store.SaveChanges();

    public void MarkScenePublished(HousingNpcScenario scene, string fingerprint, string? sentFingerprint, string? onlineFingerprint)
        => _store.MarkPublished(scene, fingerprint, sentFingerprint, onlineFingerprint);

    public void PersistScene(string sceneId, bool changed = true, long? changedAt = null)
    {
        if (!IsDecorScene(sceneId))
        {
            _store.SaveChanges();
            return;
        }

        long editedAt = changedAt ?? StageShareManager.EditTimestamp;
        _decorStore.SaveChanges();
        if (changed) NotifyDecorChanged(sceneId, editedAt);
    }

    private void NotifyDecorChanged(string sceneId, long? changedAt = null)
    {
        if (_decorStore.FindByScene(sceneId) is { } decor)
            Mediator.Publish(new DecorNpcSceneChangedMessage(decor.SourceFile, changedAt ?? StageShareManager.EditTimestamp));
    }

    private bool IsHiddenByPlace(string sceneId) => _store.GetScene(sceneId) is { HiddenByPlace: true };

    public void UnlinkShare(Guid shareId)
    {
        var linked = _store.AllScenes().FindAll(s => !s.LinkedShareIsDelegated && Guid.TryParseExact(s.LinkedShareId, "N", out var id) && id == shareId);
        if (linked.Count == 0) return;
        foreach (var scene in linked)
        {
            scene.LinkedShareId = string.Empty;
            scene.LinkedShareRevision = null;
        }
        _store.SaveChanges();
    }

    public async Task UnlinkCopyAsync(HousingNpcScenario copy)
    {
        copy.LinkedShareId = string.Empty;
        copy.LinkedShareRevision = null;
        copy.LinkedShareScope = null;
        copy.Enabled = false;
        _store.SaveChanges();
        await RefreshLocalScenesAsync().ConfigureAwait(false);
    }

    public bool ShowsCopyOf(Guid shareId)
        => _store.AllScenes().Exists(s => s is { LinkedShareIsDelegated: false, Enabled: true, HiddenByPlace: false } && PlaceImportPolicy.LinkedShareOf(s) == shareId);

    public bool IsDecorScene(string sceneId) => _decorStore.FindByScene(sceneId) != null;

    private HousingNpcScenario? FindScene(string sceneId) => _store.GetScene(sceneId) ?? _decorStore.GetScene(sceneId);

    private void AddEntry(string sceneId, HousingNpcEntry entry)
    {
        if (!IsDecorScene(sceneId))
        {
            _store.AddEntryToScene(sceneId, entry);
            return;
        }

        _decorStore.AddEntry(sceneId, entry);
        NotifyDecorChanged(sceneId);
    }

    public async Task<DecorPlace?> GetDecorPlaceAsync()
    {
        if (_dalamudUtil.IsZoning || !_dalamudUtil.IsLoggedIn) return null;
        var location = await _stagehand.GetLocationAsync().ConfigureAwait(false);
        var (territoryId, interiorId) = await _dalamudUtil.RunOnFrameworkThread(
            () => (_dalamudUtil.GetMapData().TerritoryId, _dalamudUtil.GetInteriorTerritoryId())).ConfigureAwait(false);
        if (location is { TerritoryId: > 0 } here) territoryId = here.TerritoryId;
        return _dalamudUtil.IsZoning || territoryId == 0 ? null : new DecorPlace(territoryId, interiorId);
    }

    public void AnchorEmptyDecorScene(HousingNpcScenario scene, DecorPlace place)
    {
        if (scene.Entries.Count > 0 || DecorNpcPolicy.IsSamePlace(scene, place)) return;
        scene.TerritoryId = place.TerritoryId;
        scene.InteriorTerritoryId = place.InteriorTerritoryId;
        _decorStore.SaveChanges();
    }

    private async Task<bool> CanEditHereAsync(string sceneId)
    {
        var scene = _decorStore.GetScene(sceneId);
        if (scene == null) return !await IsRefusedByGroundAsync(_store.GetScene(sceneId)).ConfigureAwait(false);

        bool inDuty = _dalamudUtil.IsInDuty;
        if (!inDuty && await GetDecorPlaceAsync().ConfigureAwait(false) is { } place)
        {
            AnchorEmptyDecorScene(scene, place);
            if (DecorNpcPolicy.IsSamePlace(scene, place)) return true;
        }

        Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"),
            Loc.Get(inDuty ? "DecorNpc.Notif.InDuty" : "DecorNpc.Notif.Elsewhere"), NotificationType.Error));
        return false;
    }

    private async Task<bool> CanAddHereAsync(string sceneId)
    {
        if (IsDecorScene(sceneId)) return await CanEditHereAsync(sceneId).ConfigureAwait(false);

        if (await GetEditableLocationAsync().ConfigureAwait(false) is not { } here) return false;
        bool outdoors = OutdoorAreas.IsOutdoor(here) || _store.GetScene(sceneId) is { HouseId: 0 };
        if (await IsRefusedByGroundAsync(_store.GetScene(sceneId)).ConfigureAwait(false)) return false;
        if (!outdoors || _store.ScenesForLocation(here).Exists(s => string.Equals(s.Id, sceneId, StringComparison.Ordinal))) return true;

        Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.Elsewhere"), NotificationType.Error));
        return false;
    }

    private async Task<LocationInfo?> GetEditableLocationAsync()
    {
        var address = LocalSharePolicy.PublishAddress(await _dalamudUtil.GetMapDataAsync().ConfigureAwait(false));
        if (address is { } here && !IsBlockedByDuty(here)) return here;

        Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"),
            Loc.Get(address == null ? "HousingNpc.Notif.NoPlace" : "HousingNpc.Notif.InDuty"), NotificationType.Error));
        return null;
    }

    public async Task RefreshPreviewAsync(string sceneId)
    {
        var scene = _decorStore.GetScene(sceneId);
        if (scene == null) return;

        var key = NpcGroupKey.ForPreview(sceneId);
        var token = BeginGroup(key);
        bool isStale = false;
        try
        {
            if (!await IsPreviewAllowedAsync(scene).ConfigureAwait(false))
            {
                if (EndGroup(key, token)) await DespawnCancelledAsync(key).ConfigureAwait(false);
                return;
            }

            token.ThrowIfCancellationRequested();
            _previewCounts.AddOrUpdate(sceneId, 1, (_, count) => count + 1);
            HousingNpcEntry[] entries = [.. scene.ShownEntries];
            using var load = _loads.Decor.Begin(HousingLoadPhase.CheckingFiles);
            var files = await _sceneFiles.ResolveAsync(NpcSceneFileResolver.CollectFiles(entries).Keys, load, token).ConfigureAwait(false);
            int placed = await PlaceGroupAsync(new SpawnRun(key, entries.Length, token), entries, sceneId, files, load).ConfigureAwait(false);
            if (placed == 0 && entries.Length > 0 && !HasRoomFor(key, entries.Length)) NotifyPreviewLimit();
            isStale = !entries.Select(e => e.Id).SequenceEqual(scene.ShownEntries.Select(e => e.Id), StringComparer.Ordinal);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Logger.LogDebug("Aperçu des PNJ du décor interrompu");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Aperçu des PNJ du décor échoué");
        }

        if (isStale && !token.IsCancellationRequested) await RefreshPreviewAsync(sceneId).ConfigureAwait(false);
    }

    private Task RefreshWantedPreviewAsync(string sceneId)
    {
        if (LivePreviews.Contains(sceneId)) return RefreshPreviewAsync(sceneId);
        Mediator.Publish(new DecorPreviewRequestedMessage());
        return Task.CompletedTask;
    }

    public Task RemovePreviewAsync(string sceneId) => RemoveGroupAsync(NpcGroupKey.ForPreview(sceneId));

    private async Task<bool> IsPreviewAllowedAsync(HousingNpcScenario scene)
        => scene.Entries.Count > 0
            && !_dalamudUtil.IsInDuty
            && await GetDecorPlaceAsync().ConfigureAwait(false) is { } place
            && DecorNpcPolicy.IsSamePlace(scene, place);

    private static CharacterData WithoutMods(CharacterData data) => new()
    {
        GlamourerData = data.GlamourerData,
        CustomizePlusData = data.CustomizePlusData,
        HeelsData = data.HeelsData,
        HonorificData = data.HonorificData,
        MoodlesData = data.MoodlesData,
        PetNamesData = data.PetNamesData,
        ManipulationData = string.Empty,
        FileReplacements = new(),
    };

    private HousingNpcEntry? FindEntry(string sceneId, string entryId)
        => FindScene(sceneId)?.Entries.FirstOrDefault(e => string.Equals(e.Id, entryId, StringComparison.Ordinal));
    
    public async Task AddMovementAtPlayerAsync(string sceneId, string entryId, bool run)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null || !await CanEditHereAsync(sceneId).ConfigureAwait(false)) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        var (position, _) = transform.Value;
        entry.Actions =
        [
            .. entry.Actions,
            new NpcMovementAction
            {
                X = position.X,
                Y = position.Y,
                Z = position.Z,
                Speed = run ? NpcMoveSpeed.Run : NpcMoveSpeed.Walk,
            },
        ];
        await PersistAndRespawnAsync(entry, sceneId).ConfigureAwait(false);
    }

    public async Task AddPathPointAtPlayerAsync(string sceneId, string entryId, int actionIndex, bool run)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null || actionIndex < 0 || actionIndex >= entry.Actions.Count) return;
        if (entry.Actions[actionIndex] is not NpcPathAction path) return;
        if (!await CanEditHereAsync(sceneId).ConfigureAwait(false)) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        var (position, _) = transform.Value;
        path.Points =
        [
            .. path.Points,
            new NpcPathPoint
            {
                X = position.X,
                Y = position.Y,
                Z = position.Z,
                Speed = run ? NpcMoveSpeed.Run : NpcMoveSpeed.Walk,
            },
        ];
        await PersistAndRespawnAsync(entry, sceneId).ConfigureAwait(false);
    }

    public async Task SetMovementToPlayerAsync(string sceneId, string entryId, int actionIndex)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null || actionIndex < 0 || actionIndex >= entry.Actions.Count) return;
        if (entry.Actions[actionIndex] is not NpcMovementAction movement) return;
        if (!await CanEditHereAsync(sceneId).ConfigureAwait(false)) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        (movement.X, movement.Y, movement.Z) = (transform.Value.Position.X, transform.Value.Position.Y, transform.Value.Position.Z);
        await PersistAndRespawnAsync(entry, sceneId).ConfigureAwait(false);
    }

    public async Task SetActionRotationToPlayerAsync(string sceneId, string entryId, int actionIndex)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null || actionIndex < 0 || actionIndex >= entry.Actions.Count) return;
        if (entry.Actions[actionIndex] is not NpcRotationAction rot) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        rot.TargetRotation = transform.Value.Rotation;
        await PersistAndRespawnAsync(entry, sceneId).ConfigureAwait(false);
    }

    private async Task OnEnteredAsync(LocationInfo loc, bool keepShared = false, bool onlyIfIncomplete = false)
    {
        _isClearedByPlayer = false;
        _currentLocation = loc;
        try
        {
            _currentInteriorTerritoryId = await _dalamudUtil.GetInteriorTerritoryIdAsync().ConfigureAwait(false);
            _store.StampInteriorTerritory(loc, _currentInteriorTerritoryId);
        }
        catch (Exception ex)
        {
            _currentInteriorTerritoryId = 0;
            Logger.LogWarning(ex, "Lecture du plan intérieur échouée");
        }

        bool nothingHere = false;
        List<HousingNpcEntry> lacking = [];
        var token = _visit.Token;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _localPassStarted.TrySetResult();
        try
        {
            var here = _store.ScenesForLocation(loc);
            var scenes = LocalSharePolicy.ShownHere(here, _accountScope);
            int total = scenes.Sum(s => s.ShownEntries.Count());
            bool blocked = IsBlockedByDuty(loc);
            if (onlyIfIncomplete && !blocked && total > 0 && CountInGroup(NpcGroupKey.HousingLocal) == total) return;
            PlacementCount++;

            var covered = scenes.Where(s => s.LinkedShareIsDelegated).Select(s => s.LinkedShareId).ToHashSet(StringComparer.Ordinal);
            bool isUncovered = keepShared && !_coveredShares.IsSubsetOf(covered);
            if (isUncovered) Interlocked.Exchange(ref _uncoveredShares, [.. _coveredShares.Except(covered, StringComparer.Ordinal)]);
            _coveredShares = covered;
            bool hasOwnChanged = HasOwnShownChanged(here);
            if (isUncovered || (keepShared && hasOwnChanged)) Mediator.Publish(new HousingScenarioSyncPreferenceChangedMessage());

            if (keepShared && !LocalSharePolicy.ReplacesShared(scenes, SharedShareId))
                await DespawnAsync(Detach(n => n.Group == NpcGroupKey.HousingLocal)).ConfigureAwait(false);
            else await DespawnHousingInternalAsync().ConfigureAwait(false);

            if (blocked) return;

            if (total == 0)
            {
                nothingHere = !here.Exists(s => s.HiddenByPlace || s.Entries.Exists(e => e.IsOff));
                return;
            }

            Logger.LogInformation("Scènes PNJ : {SceneCount} scène(s) activée(s), {NpcCount} PNJ pour la room {Server}:{Territory}:{Ward}:{House}:{Division}:{Room}",
                scenes.Count, total, loc.ServerId, loc.TerritoryId, loc.WardId, loc.HouseId, loc.DivisionId, loc.RoomId);

            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var entries = scenes.SelectMany(s => s.ShownEntries.Select(e => (Entry: e, SceneId: s.Id))).ToList();
            using var load = _loads.Npc.Begin(HousingLoadPhase.CheckingFiles, outdoor: OutdoorAreas.IsOutdoor(loc));
            var files = await _sceneFiles.ResolveAsync(NpcSceneFileResolver.CollectFiles(entries.Select(e => e.Entry)).Keys, load, token).ConfigureAwait(false);
            lacking = EntriesToComplete(scenes, files);
            var run = new SpawnRun(NpcGroupKey.HousingLocal, entries.Count, token);
            Reserve(run);
            try
            {
                load.Enter(HousingLoadPhase.Placing, entries.Count);
                await SpawnBatchAsync(entries, run, files, load).ConfigureAwait(false);
                load.Complete();
            }
            finally { ReleaseRun(run); }
            Logger.LogInformation("Scènes PNJ : {NpcCount} PNJ en place en {Elapsed} ms", total, elapsed.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Logger.LogDebug("Scènes PNJ interrompues : lieu quitté");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Spawn du scénario PNJ échoué");
        }
        finally
        {
            _gate.Release();
        }

        if (lacking.Count > 0) _ = RunSafeAsync(() => DownloadMissingFilesAsync(loc, lacking, token), "Téléchargement des mods de PNJ");

        // Hors du verrou : purement informatif, et l'aller-retour framework n'a pas à le retenir.
        if (nothingHere && !OutdoorAreas.IsOutdoor(loc)) await SuggestReassignAsync(loc).ConfigureAwait(false);
    }

    private List<HousingNpcEntry> EntriesToComplete(IEnumerable<HousingNpcScenario> scenes, IReadOnlyDictionary<string, string> files)
    {
        var entries = scenes.SelectMany(s => s.ShownEntries)
            .Where(e => NpcSceneFileResolver.CollectFiles([e]).Keys.Any(h => !files.ContainsKey(h))).ToList();
        _lacksFiles = entries.Count > 0;
        lock (_requestedFiles)
        {
            bool isNew = false;
            foreach (string hash in NpcSceneFileResolver.CollectFiles(entries).Keys.Where(h => !files.ContainsKey(h))) isNew |= _requestedFiles.Add(hash);
            return isNew ? entries : [];
        }
    }

    private async Task DownloadMissingFilesAsync(LocationInfo location, List<HousingNpcEntry> entries, CancellationToken token)
    {
        try
        {
            using var load = _loads.Npc.Begin(HousingLoadPhase.CheckingFiles, outdoor: OutdoorAreas.IsOutdoor(location));
            var wanted = NpcSceneFileResolver.CollectFiles(entries).Keys;
            var before = await _sceneFiles.ResolveAsync(wanted, load, token).ConfigureAwait(false);
            var files = await _sceneFiles.ResolveOrDownloadAsync("HousingNpcLocal", entries, load, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (files.Count <= before.Count || _currentLocation != location) return;
            load.Complete();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Logger.LogDebug("Mods de PNJ : téléchargement interrompu, lieu quitté");
            return;
        }
        await RefreshLocalScenesAsync().ConfigureAwait(false);
    }

    private async Task RetryMissingFilesAsync()
    {
        await Task.Delay(Random.Shared.Next(2000, 8000)).ConfigureAwait(false);
        if (_currentLocation == null || _dalamudUtil.IsZoning) return;
        lock (_requestedFiles) _requestedFiles.Clear();
        await RefreshLocalScenesAsync().ConfigureAwait(false);
    }

    private async Task OnLeftAsync()
    {
        _currentLocation = null;
        _currentInteriorTerritoryId = 0;
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DespawnHousingInternalAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Chez soi, sans aucune scène pour ce logement mais avec des scènes rattachées ailleurs : signale
    /// une fois (par logement et par session) qu'elles sont récupérables, sinon l'utilisateur les croit perdues.
    /// </summary>
    private async Task SuggestReassignAsync(LocationInfo loc)
    {
        try
        {
            string key = $"{loc.ServerId}:{loc.TerritoryId}:{loc.WardId}:{loc.HouseId}:{loc.DivisionId}:{loc.RoomId}";
            if (!_reassignHintShown.Add(key)) return;

            var orphans = _store.ScenesNotAtLocation(loc).Where(s => s.HouseId != 0 && s.Entries.Count > 0).ToList();
            if (orphans.Count == 0) return;

            // Ne rien suggérer chez les autres : la réattribution n'a de sens que dans son propre logement.
            if (!await _dalamudUtil.RunOnFrameworkThread(() => _dalamudUtil.OwnsCurrentHouse()).ConfigureAwait(false)) return;

            // Un plan différent invaliderait les coordonnées : on ne pousse la suggestion que si
            // au moins une scène est géométriquement compatible, ou d'origine inconnue.
            if (_currentInteriorTerritoryId != 0
                && orphans.All(s => s.InteriorTerritoryId != 0 && s.InteriorTerritoryId != _currentInteriorTerritoryId))
                return;

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"),
                string.Format(Loc.Get("HousingNpc.Notif.OrphanScenes"), orphans.Count), NotificationType.Info,
                TimeSpan.FromSeconds(12)));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Suggestion de réattribution échouée");
        }
    }

    
    
    public async Task<bool> ApplySharedSceneAsync(Guid shareId, HousingNpcScenario scene, IReadOnlyDictionary<string, string> files,
        HousingLoadTracker.Operation load, CancellationToken token)
    {
        await WaitForLocalPassAsync(token).ConfigureAwait(false);
        lock (_stateLock) _sharedShareId = shareId;
        int losses = Volatile.Read(ref _sharedLosses);
        await RunGroupAsync(NpcGroupKey.HousingShared, [.. scene.ShownEntries], scene.Id, files, load, token).ConfigureAwait(false);
        return Volatile.Read(ref _sharedLosses) == losses;
    }

    public Task RemoveSharedSceneAsync() => RemoveGroupAsync(NpcGroupKey.HousingShared);

    public Task<int> ApplyGroupAsync(NpcGroupKey key, IReadOnlyList<HousingNpcEntry> entries, IReadOnlyDictionary<string, string> files,
        HousingLoadTracker.Operation load, CancellationToken token)
        => RunGroupAsync(key, entries, string.Empty, files, load, token);

    public async Task RemoveGroupAsync(NpcGroupKey key)
    {
        CancelGroup(key);
        await DespawnCancelledAsync(key).ConfigureAwait(false);
    }

    private async Task DespawnCancelledAsync(NpcGroupKey key)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DespawnAsync(Detach(n => n.Group == key && (key.IsHousing || n.Run.Cancelled))).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task<int> RunGroupAsync(NpcGroupKey key, IReadOnlyList<HousingNpcEntry> entries, string sceneId,
        IReadOnlyDictionary<string, string> files, HousingLoadTracker.Operation load, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CancellationToken[] sources = [token, BeginGroup(key), key.IsHousing ? _visit.Token : CancellationToken.None];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sources);
        var snapshot = entries.ToArray();
        return await PlaceGroupAsync(new SpawnRun(key, snapshot.Length, linked.Token, sources), snapshot, sceneId, files, load).ConfigureAwait(false);
    }

    private async Task<int> PlaceGroupAsync(SpawnRun run, IReadOnlyList<HousingNpcEntry> entries, string sceneId,
        IReadOnlyDictionary<string, string> files, HousingLoadTracker.Operation load)
    {
        var key = run.Group;
        int placed = 0;

        await _gate.WaitAsync(run.Token).ConfigureAwait(false);
        bool gateHeld = true;
        try
        {
            run.ThrowIfCancelled();
            await DespawnAsync(Detach(n => n.Group == key)).ConfigureAwait(false);
            if (entries.Count == 0) return 0;

            if (!TryReserve(run))
            {
                Logger.LogWarning("Groupe de PNJ {Kind} refusé : {Count} PNJ demandés, plafond de {Max} au total",
                    key.Kind, entries.Count, MaxActorsForDecor);
                return 0;
            }

            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            foreach (var entry in entries) entry.MigrateLegacyToActions();
            load.Enter(HousingLoadPhase.Placing, entries.Count);

            int batchSize = key.IsHousing ? entries.Count : MaxParallelSpawns;
            foreach (var batch in entries.Select(e => (Entry: e, SceneId: sceneId)).Chunk(batchSize))
            {
                if (!gateHeld)
                {
                    await _gate.WaitAsync(run.Token).ConfigureAwait(false);
                    gateHeld = true;
                }

                run.ThrowIfCancelled();
                placed += await SpawnBatchAsync(batch, run, files, load).ConfigureAwait(false);

                if (key.IsHousing) continue;
                gateHeld = false;
                _gate.Release();
            }

            run.ThrowIfCancelled();
            load.Complete();
            if (WasCutByLoading(placed, entries.Count, run)) MarkLost(run);
            Logger.LogInformation("Groupe de PNJ {Kind} appliqué : {Placed} PNJ sur {Count} en {Elapsed} ms",
                key.Kind, placed, entries.Count, elapsed.ElapsedMilliseconds);
            return placed;
        }
        catch (OperationCanceledException) when (run.Cancelled)
        {
            if (!gateHeld)
            {
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                gateHeld = true;
            }
            await DespawnAsync(Detach(n => ReferenceEquals(n.Run, run))).ConfigureAwait(false);
            throw;
        }
        finally
        {
            ReleaseRun(run);
            await ReleaseGPoseSlotIfIdleAsync().ConfigureAwait(false);
            if (gateHeld) _gate.Release();
        }
    }

    private async Task<bool> SpawnEntryInternalAsync(HousingNpcEntry entry, string sceneId, SpawnRun run,
        IReadOnlyDictionary<string, string>? files, HousingLoadTracker.Operation.Item? progress = null)
    {
        run.ThrowIfCancelled();
        var name = MakeNpcName(Interlocked.Increment(ref _nameSeq) - 1);
        var pos = new System.Numerics.Vector3(entry.X, entry.Y, entry.Z);
        bool hasLive = entry.LiveData != null;

        // Avec du live data, le draw est différé : la collection Penumbra doit être en place avant
        // que le jeu ne charge le moindre modèle, sinon les pièces chargées entre-temps restent en
        // vanilla (de façon aléatoire — c'était le bug de la coupe de cheveux qui manquait).
        var (address, tableIndex) = await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            run.RefusedByLoading |= _dalamudUtil.IsAway;
            if (run.Cancelled || run.RefusedByLoading) return (nint.Zero, -1);
            var actor = _spawner.Spawn(name, pos, entry.Rotation, entry.Appearance, 0, deferDraw: hasLive);
            return actor == null ? (nint.Zero, -1) : (actor.Address, (int)actor.ObjectIndex);
        }).ConfigureAwait(false);
        if (address == nint.Zero)
        {
            run.ThrowIfCancelled();
            return false;
        }

        NpcLiveHandle? live = null;
        try
        {
            if (hasLive)
            {
                var preparation = await _liveAppearance.PrepareCollectionAsync(address, tableIndex, name, entry.LiveData!, files, run.Token).ConfigureAwait(false);
                live = preparation.Handle;
                progress?.Reach(0.25f);
                if (!preparation.SafeToDraw)
                {
                    Logger.LogWarning("Spawn du PNJ abandonné : collection non confirmée sur son index, l'acteur est retiré");
                    await DiscardActorAsync(address, tableIndex, name, live).ConfigureAwait(false);
                    return false;
                }

                run.ThrowIfCancelled();

                // Le draw ne démarre qu'ici, collection assignée ET confirmée effective.
                await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    if (_spawner.ResolveIfAlive(tableIndex, address, name) != nint.Zero) _spawner.BeginDraw(address, entry.Appearance);
                }).ConfigureAwait(false);

                if (!await WaitUntilRenderedAsync(address, tableIndex, name, run.Token).ConfigureAwait(false))
                {
                    Logger.LogWarning("PNJ {EntryId} disparu pendant sa création, nettoyage", entry.Id);
                    await DiscardActorAsync(address, tableIndex, name, live).ConfigureAwait(false);
                    return false;
                }
                progress?.Reach(0.6f);

                if (live != null)
                    await _liveAppearance.FinalizeAsync(live, entry.LiveData!, run.Token).ConfigureAwait(false);

                run.ThrowIfCancelled();

                await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    if (_spawner.ResolveIfAlive(tableIndex, address, name) != nint.Zero)
                        NativeNpcSpawner.ApplyDisplayFlags(address, entry.Appearance);
                }).ConfigureAwait(false);
            }

            var poseTimeline = _poseCatalog.Resolve(entry.PoseKey);
            if (poseTimeline == 0 && !string.IsNullOrEmpty(entry.PoseKey))
                Logger.LogWarning("Variante de pose « {Key} » inconnue de ce client, le PNJ garde la pose par défaut", entry.PoseKey);

            var npc = new SpawnedNpc(address, tableIndex, name, live, run, entry.Id);
            if (await _dalamudUtil.RunOnFrameworkThread(() => TryRegister(npc, entry, sceneId, poseTimeline)).ConfigureAwait(false))
                return true;

            run.ThrowIfCancelled();
            Logger.LogWarning("PNJ {EntryId} disparu avant la fin de sa création, nettoyage", entry.Id);
            await DiscardActorAsync(address, tableIndex, name, live).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            bool cancelled = ex is OperationCanceledException && run.Cancelled;
            if (cancelled)
                Logger.LogDebug("Spawn du PNJ annulé, nettoyage de l'acteur et de sa collection");
            else
                Logger.LogWarning(ex, "Spawn du PNJ interrompu, nettoyage de l'acteur et de sa collection");
            await DiscardActorAsync(address, tableIndex, name, live).ConfigureAwait(false);
            if (cancelled) throw;
            // On abandonne ce PNJ sans propager : les autres entrées de la scène doivent aboutir.
            return false;
        }
    }

    private async Task DiscardActorAsync(nint address, int tableIndex, string name, NpcLiveHandle? live)
    {
        try
        {
            if (live != null) await _liveAppearance.RevertAsync(live).ConfigureAwait(false);
            await _dalamudUtil.RunOnFrameworkThread(() => _spawner.Despawn(_spawner.ResolveIfAlive(tableIndex, address, name))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Nettoyage après spawn interrompu incomplet");
        }
    }

    private bool IsAlive(SpawnedNpc npc) => _spawner.ResolveIfAlive(npc.TableIndex, npc.Address, npc.Name) != nint.Zero;

    private bool TryRegister(SpawnedNpc npc, HousingNpcEntry entry, string sceneId, ushort poseTimeline)
    {
        if (!IsAlive(npc)) return false;

        var runtime = entry.Actions.Count == 0 ? null : new ActionRuntime
        {
            Actions = entry.Actions.ToArray(),
            GroupId = SyncGroupId(npc.Group, sceneId),
            Looping = entry.Looping,
            LoopDelay = entry.LoopDelay,
            WaitLeft = 1f,
        };

        bool sharedLost;
        lock (_stateLock)
        {
            if (npc.Run.Cancelled) return false;

            sharedLost = PruneActors(previous => previous.Address == npc.Address);
            _spawned.Add(npc);
            npc.Run.Reserved--;
            _anchors[npc.Address] = new Anchor
            {
                Pos = new System.Numerics.Vector3(entry.X, entry.Y, entry.Z),
                Rot = entry.Rotation,
            };
            if (poseTimeline != 0) _poses[npc.Address] = poseTimeline;
            if (runtime != null) _runtimes[npc.Address] = runtime;
        }
        if (sharedLost) AnnounceSharedLoss();

        try
        {
            if (poseTimeline != 0) NativeNpcSpawner.PlayTimeline(npc.Address, poseTimeline);
            if (entry.FacePlayer) npc.LookAtId = _lookAt.LookAt(npc.Address, _dalamudUtil.GetPlayerPointer());
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Pose ou regard du PNJ {EntryId} non appliqué", npc.EntryId);
        }
        return true;
    }
    
    private async Task<bool> WaitUntilRenderedAsync(nint address, int tableIndex, string name, CancellationToken token, int timeoutMs = 6000)
    {
        const int stepMs = 100;
        for (int elapsed = 0; elapsed < timeoutMs; elapsed += stepMs)
        {
            var (alive, rendered) = await _dalamudUtil.RunOnFrameworkThread(
                () => _spawner.ResolveIfAlive(tableIndex, address, name) == nint.Zero ? (false, false) : (true, NativeNpcSpawner.HasDrawObject(address))).ConfigureAwait(false);
            if (!alive) return false;
            if (rendered) return true;
            await Task.Delay(stepMs, token).ConfigureAwait(false);
        }
        Logger.LogWarning("PNJ {Addr:X} non rendu après {Timeout}ms — apparence appliquée malgré tout", address, timeoutMs);
        return true;
    }
    
    private async Task DespawnEverythingInternalAsync()
    {
        _lookAt.Clear();
        var spawned = Detach(_ => true);
        await _dalamudUtil.RunOnFrameworkThread(RemoveLeftBehind).ConfigureAwait(false);
        await DespawnAsync(spawned).ConfigureAwait(false);
    }

    private Task DespawnHousingInternalAsync()
    {
        var removed = Detach(n => n.Group.IsHousing);
        if (removed.Exists(n => n.Group == NpcGroupKey.HousingShared))
            Mediator.Publish(new HousingNpcSharedScenePurgedMessage());
        return DespawnAsync(removed);
    }

    private List<SpawnedNpc> Detach(Predicate<SpawnedNpc> match)
    {
        lock (_stateLock)
        {
            var removed = _spawned.FindAll(match);
            foreach (var npc in removed) RemoveState(npc);
            return removed;
        }
    }

    private void RemoveState(SpawnedNpc npc)
    {
        _spawned.Remove(npc);
        _runtimes.Remove(npc.Address);
        _anchors.Remove(npc.Address);
        _movedActors.Remove(npc.Address);
        _poses.Remove(npc.Address);
    }

    private async Task DespawnAsync(List<SpawnedNpc> npcs)
    {
        foreach (var batch in npcs.Chunk(MaxParallelDespawns))
            await Task.WhenAll(batch.Select(DespawnOneAsync)).ConfigureAwait(false);

        await ReleaseGPoseSlotIfIdleAsync().ConfigureAwait(false);
    }

    private async Task DespawnOneAsync(SpawnedNpc npc)
    {
        try
        {
            if (npc.Live != null) await _liveAppearance.RevertAsync(npc.Live).ConfigureAwait(false);
            await _dalamudUtil.RunOnFrameworkThread(() => DespawnActor(npc)).ConfigureAwait(false);
        }
        catch (Exception ex) { Logger.LogWarning(ex, "Despawn PNJ échoué ({Addr:X})", npc.Address); }
    }

    private void DespawnActor(SpawnedNpc npc)
    {
        if (!IsAlive(npc))
        {
            bool reused;
            lock (_stateLock) reused = _spawned.Exists(n => n.Address == npc.Address);
            if (!reused) _lookAt.Forget(npc.LookAtId);
            return;
        }

        _lookAt.LookAtNothing(npc.Address);
        _spawner.Despawn(npc.Address);
    }

    private async Task ReleaseGPoseSlotIfIdleAsync()
    {
        try
        {
            await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                lock (_stateLock)
                {
                    if (_spawned.Count != 0 || _activeRuns.Count != 0) return;
                }
                _spawner.ReleaseGPoseSlot();
            }).ConfigureAwait(false);
        }
        catch (Exception ex) { Logger.LogWarning(ex, "Libération du slot d'objet neutralisé échouée"); }
    }

    private void RemoveLeftBehind()
    {
        List<SpawnedNpc> left;
        bool idle;
        lock (_stateLock)
        {
            if (_leftBehind.Count == 0) return;
            left = [.. _leftBehind];
            _leftBehind.Clear();
            idle = _spawned.Count == 0 && _activeRuns.Count == 0;
        }

        foreach (var npc in left.Where(IsAlive)) _spawner.Despawn(npc.Address);
        if (idle) _spawner.ReleaseGPoseSlot();
    }

    private void ForgetSpawned()
    {
        _lookAt.Clear();
        List<SpawnedNpc> spawned;
        lock (_stateLock)
        {
            _runtimes.Clear();
            _anchors.Clear();
            _movedActors.Clear();
            _poses.Clear();
            spawned = _spawned.ToList();
            _spawned.Clear();
            _leftBehind.AddRange(spawned);
        }

        foreach (var npc in spawned)
        {
            if (npc.Live == null) continue;
            npc.Live.DisposeHandler();
            RevertLiveSafe(npc.Live);
        }
    }

    // Le revert n'est pas attendu (appelé depuis le framework thread), mais ne doit pas
    // remonter une exception non observée.
    private void RevertLiveSafe(NpcLiveHandle live)
    {
        _ = Task.Run(async () =>
        {
            try { await _liveAppearance.RevertAsync(live).ConfigureAwait(false); }
            catch (Exception ex) { Logger.LogWarning(ex, "Revert de l'apparence live échoué"); }
        });
    }

    // Appelé sous _stateLock, sur le thread du jeu.
    private bool PruneActors(Predicate<SpawnedNpc> isGone)
    {
        bool sharedLost = false;
        for (int i = _spawned.Count - 1; i >= 0; i--)
        {
            var npc = _spawned[i];
            if (!isGone(npc)) continue;

            RemoveState(npc);
            sharedLost |= npc.Group == NpcGroupKey.HousingShared;
            MarkLost(npc.Run);
            _lookAt.Forget(npc.LookAtId);
            if (npc.Live != null)
            {
                npc.Live.DisposeHandler();
                RevertLiveSafe(npc.Live);
            }
            Logger.LogWarning("PNJ {Addr:X} disparu (acteur libéré par le jeu), état nettoyé", npc.Address);
        }
        return sharedLost;
    }

    private void AnnounceSharedLoss()
    {
        Interlocked.Increment(ref _sharedLosses);
        Mediator.Publish(new HousingNpcSharedScenePurgedMessage());
    }

    // ---- Moteur de séquence d'actions (avancé chaque frame) ----

    private void OnFrameworkUpdate()
    {
        float dt = (float)_moveClock.Elapsed.TotalSeconds;
        _moveClock.Restart();

        // Snapshots sous verrou : un spawn/despawn concurrent (thread pool) muterait les collections
        // en pleine itération. Le travail lui-même se fait hors verrou.
        KeyValuePair<nint, ActionRuntime>[] runtimes;
        (nint Address, System.Numerics.Vector3 Pos, float Rot)[] moved;
        bool sharedLost, idle;
        _spawner.DropLostGPoseSlot();
        RemoveLeftBehind();
        lock (_stateLock)
        {
            if (_spawned.Count == 0) return;
            sharedLost = PruneActors(npc => !IsAlive(npc));
            idle = _spawned.Count == 0 && _activeRuns.Count == 0;
            runtimes = _runtimes.ToArray();
            moved = _movedActors.Where(_anchors.ContainsKey).Select(a => (a, _anchors[a].Pos, _anchors[a].Rot)).ToArray();
            _movedActors.Clear();
        }

        if (idle) _spawner.ReleaseGPoseSlot();

        if (sharedLost) AnnounceSharedLoss();

        foreach (var (address, pos, rot) in moved)
            NativeNpcSpawner.SetTransform(address, pos, rot);

        if (runtimes.Length > 0 && dt > 0f && dt <= 0.5f)
        {
            foreach (var kv in runtimes)
            {
                try { AdvanceActions(kv.Key, kv.Value, dt); }
                catch (Exception ex) { Logger.LogWarning(ex, "Avance de séquence PNJ échouée"); }
            }
            ReleaseSyncBarriers(runtimes);
        }

        _poseHoldLeft -= dt;
        if (_poseHoldLeft <= 0f)
        {
            _poseHoldLeft = PoseHoldInterval;
            HoldPoses(runtimes);
        }

        // Snapshot pris APRÈS l'avance : les actions viennent de mettre les ancres à jour, les
        // ré-imposer depuis un état antérieur annulerait le déplacement de la frame.
        (nint Address, System.Numerics.Vector3 Pos, float Rot)[] anchors;
        lock (_stateLock)
        {
            anchors = _spawned
                .Where(n => _anchors.ContainsKey(n.Address))
                .Select(n => (n.Address, _anchors[n.Address].Pos, _anchors[n.Address].Rot))
                .ToArray();
        }

        foreach (var (address, pos, rot) in anchors)
            NativeNpcSpawner.SetTransform(address, pos, rot);
    }

    private static void ReleaseSyncBarriers(KeyValuePair<nint, ActionRuntime>[] runtimes)
    {
        foreach (var group in runtimes.Select(kv => kv.Value).GroupBy(r => r.GroupId, StringComparer.Ordinal))
        {
            var active = group.Where(r => !r.Finished).ToList();
            if (active.Count == 0 || !active.TrueForAll(r => r.AtSync)) continue;

            foreach (var rt in active)
            {
                rt.AtSync = false;
                Advance(rt);
            }
        }
    }
    
    /// <summary>
    /// Repose les variantes de posture que le jeu ou la séquence ont écrasées. Un PNJ sans séquence
    /// n'a personne d'autre pour le faire, et une séquence qui boucle repasse par des animations de
    /// déplacement : sans ce rattrapage, la pose ne tiendrait que jusqu'à la première action.
    /// </summary>
    private void HoldPoses(KeyValuePair<nint, ActionRuntime>[] runtimes)
    {
        SpawnedNpc[] posed;
        lock (_stateLock)
        {
            if (_poses.Count == 0) return;
            posed = _spawned.Where(n => _poses.ContainsKey(n.Address)).ToArray();
        }

        foreach (var npc in posed)
        {
            nint addr = npc.Address;
            var runtime = Array.Find(runtimes, kv => kv.Key == addr).Value;
            if (runtime != null && ActionOwnsAnimation(runtime)) continue;
            if (!IsAlive(npc)) continue;

            try { TryHoldPose(addr); }
            catch (Exception ex) { Logger.LogWarning(ex, "Reprise de la variante de pose échouée ({Addr:X})", addr); }
        }
    }

    private void RestIdle(nint addr)
    {
        if (TryHoldPose(addr)) return;
        if (NativeNpcSpawner.IsHoldingPose(addr)) return;
        NativeNpcSpawner.SetMovementAnim(addr, NativeNpcSpawner.MoveAnim.Idle);
    }

    /// <summary>Repose la variante de posture si l'acteur en a une et qu'il l'a perdue.</summary>
    private bool TryHoldPose(nint addr)
    {
        ushort timeline;
        lock (_stateLock)
        {
            if (!_poses.TryGetValue(addr, out timeline) || timeline == 0) return false;
        }

        if (NativeNpcSpawner.GetBaseOverride(addr) != timeline)
            NativeNpcSpawner.PlayTimeline(addr, timeline);
        return true;
    }

    private bool HasPoseVariant(nint addr)
    {
        lock (_stateLock) return _poses.TryGetValue(addr, out var t) && t != 0;
    }

    // La variante est reprise dès que le PNJ n'a rien de plus précis à jouer : une action de
    // déplacement, une émote en cours ou une action Timeline explicite gardent la main.
    private static bool ActionOwnsAnimation(ActionRuntime rt)
    {
        if (rt.PoseSuspended > 0f || rt.AwaitingEmote) return true;
        if (rt.Finished || rt.Index >= rt.Actions.Length) return false;
        return rt.Actions[rt.Index] is NpcMovementAction or NpcPathAction or NpcRotationAction or NpcTimelineAction;
    }

    private void AdvanceActions(nint addr, ActionRuntime rt, float dt)
    {
        if (rt.PoseSuspended > 0f) rt.PoseSuspended -= dt;
        if (rt.Actions.Length == 0 || rt.Finished) return;
        if (rt.Index >= rt.Actions.Length)
        {
            if (!rt.Looping) { rt.Finished = true; RestIdle(addr); return; }
            rt.Index = 0;
            rt.WaitLeft = rt.LoopDelay;
            return;
        }

        if (rt.WaitLeft > 0f) { rt.WaitLeft -= dt; return; }

        // Rendez-vous atteint : on attend les autres PNJ de la scène (libération dans ReleaseSyncBarriers).
        if (rt.AtSync)
        {
            rt.SyncTimeout -= dt;
            if (rt.SyncTimeout <= 0f) { rt.AtSync = false; Advance(rt); } // garde-fou : un PNJ ne se présente jamais
            return;
        }

        if (rt.AwaitingEmote)
        {
            rt.EmoteGrace -= dt;
            rt.EmoteElapsed += dt;
            if (rt.EmoteGrace > 0f) return;
            if (rt.EmoteStay)
            {
                // Pose tenue : l'émote a été jouée, on n'y retouche plus et on n'attend pas qu'elle
                // « finisse » — une pose assise ou couchée ne se termine jamais d'elle-même. La
                // relancer relèverait le PNJ pour le rasseoir aussitôt : c'est le va-et-vient
                // observé sur les PNJ assis. Une durée explicite reste respectée.
                if (rt.EmoteDuration > 0f && rt.EmoteElapsed < rt.EmoteDuration) return;
            }
            else if (rt.EmoteDuration > 0f)
            {
                if (rt.EmoteLoopThis && !NativeNpcSpawner.IsEmoting(addr)) NativeNpcSpawner.PlayEmote(addr, rt.CurrentEmote);
                if (rt.EmoteElapsed < rt.EmoteDuration) return;
            }
            else if (rt.EmoteElapsed < MaxEmoteWaitSeconds)
            {
                // Sans durée choisie, on attend la fin de l'émote — mais jamais au-delà du garde-fou.
                if (rt.EmoteLoopThis)
                {
                    if (!NativeNpcSpawner.IsEmoting(addr))
                        NativeNpcSpawner.PlayEmote(addr, rt.CurrentEmote);
                    return;
                }

                if (NativeNpcSpawner.IsEmoting(addr)) return;
            }
            else if (!rt.EmoteLoopThis)
            {
                // Une émote explicitement bouclée qui dure est le comportement demandé, pas une
                // anomalie : seule une émote unique qui ne se termine jamais mérite d'être signalée.
                Logger.LogDebug("Émote {Emote} sans durée toujours en cours après {Timeout}s, la séquence continue",
                    rt.CurrentEmote, MaxEmoteWaitSeconds);
            }

            rt.AwaitingEmote = false;
            rt.WaitLeft = PostEmotePause; 
            Advance(rt);
            return;
        }

        var action = rt.Actions[rt.Index];
        if (!action.Enabled) { Advance(rt); return; }

        switch (action)
        {
            case NpcEmoteAction e: StepEmote(addr, rt, e); break;
            case NpcMovementAction m: rt.HeldEmote = 0; StepMove(addr, rt, m.X, m.Y, m.Z, SpeedOf(m.Speed, m.CustomSpeed), AnimOf(m.Speed), dt); break;
            case NpcPathAction p: rt.HeldEmote = 0; StepPath(addr, rt, p, dt); break;
            case NpcRotationAction r: StepRotation(addr, rt, r.TargetRotation, dt); break;
            case NpcWaitAction w: rt.WaitLeft = w.Duration; RestIdle(addr); Advance(rt); break;
            // « Immobile » est une demande explicite de retour au repos : elle rompt la pose tenue par
            // une émote, mais laisse revenir la variante de posture, qui est justement ce repos-là.
            case NpcIdleAction: rt.HeldEmote = 0; RestIdle(addr); Advance(rt); break;
            case NpcVisibilityAction v: NativeNpcSpawner.SetVisible(addr, v.Visible); Advance(rt); break;
            case NpcTimelineAction t: rt.HeldEmote = 0; StepTimeline(addr, rt, t); break;
            case NpcSyncAction:
                RestIdle(addr);
                rt.AtSync = true;
                rt.SyncTimeout = SyncTimeoutSeconds;
                break;
            default: Advance(rt); break;
        }
    }

    private static void StepTimeline(nint addr, ActionRuntime rt, NpcTimelineAction t)
    {
        if (t.TimelineIds.Count == 0) { Advance(rt); return; }
        foreach (var id in t.TimelineIds) NativeNpcSpawner.PlayTimeline(addr, id);
        rt.WaitLeft = t.Duration > 0f ? t.Duration : DefaultTimelineDuration;
        rt.PoseSuspended = rt.WaitLeft;
        Advance(rt);
    }

    private void StepEmote(nint addr, ActionRuntime rt, NpcEmoteAction e)
    {
        if (e.Emote == 0) { Advance(rt); return; }

        // Une variante de posture est plus précise que la pose de base : jouer l'émote la ferait
        // sauter à chaque tour de séquence, pour la voir revenir aussitôt.
        if (e.StayInPose && HasPoseVariant(addr))
        {
            RestIdle(addr);
            rt.WaitLeft = MathF.Max(PostEmotePause, rt.LoopDelay);
            Advance(rt);
            return;
        }

        // Le PNJ tient déjà cette pose : la rejouer le relèverait pour le remettre dedans. C'est ce
        // qui faisait « resetter » un personnage assis à chaque tour de séquence, puisqu'une scène
        // boucle par défaut et qu'une pose tenue rend la main aussitôt.
        // On ne la rejoue que si le PNJ en est réellement sorti. C'est le jeu qui tranche : une émote
        // assise le ramène à sa pose, une émote debout l'en fait sortir — inutile de tenir une liste
        // des émotes compatibles avec la position assise, il suffit de regarder où il en est.
        if (e.StayInPose && rt.HeldEmote == e.Emote && NativeNpcSpawner.IsHoldingPose(addr))
        {
            rt.WaitLeft = MathF.Max(PostEmotePause, rt.LoopDelay);
            Advance(rt);
            return;
        }

        if (e.Loop && !e.StayInPose && rt.CurrentEmote == e.Emote && NativeNpcSpawner.IsEmoting(addr))
        {
            rt.AwaitingEmote = true;
            rt.EmoteGrace = 0.5f;
            rt.EmoteElapsed = 0f;
            rt.EmoteStay = false;
            rt.EmoteLoopThis = true;
            rt.EmoteDuration = e.Duration;
            return;
        }

        RestIdle(addr);
        NativeNpcSpawner.PlayEmote(addr, e.Emote);
        // La pose retenue survit à une émote intercalée : un PNJ assis qui salue reste assis, et
        // c'est IsHoldingPose qui dira au prochain tour s'il faut la rétablir ou non. L'effacer ici
        // faisait rejouer la pose à chaque tour — le PNJ se relevait pour se rasseoir aussitôt.
        if (e.StayInPose) rt.HeldEmote = e.Emote;
        rt.AwaitingEmote = true;
        rt.EmoteGrace = 0.5f;
        rt.EmoteElapsed = 0f;
        rt.CurrentEmote = e.Emote;
        // « Garder la pose » l'emporte sur « boucler » : les deux sont contradictoires, et c'est
        // le plus précis des deux qui dit ce que l'auteur de la scène veut vraiment.
        rt.EmoteStay = e.StayInPose;
        rt.EmoteLoopThis = e.Loop && !e.StayInPose;
        rt.EmoteDuration = e.Duration;
    }
    
    private void StepMove(nint addr, ActionRuntime rt, float x, float y, float z, float speed, NativeNpcSpawner.MoveAnim anim, float dt)
    {
        if (MoveToward(addr, new System.Numerics.Vector3(x, y, z), speed, anim, dt))
        {
            NativeNpcSpawner.SetMovementAnim(addr, NativeNpcSpawner.MoveAnim.Idle);
            Advance(rt);
        }
    }

    private void StepPath(nint addr, ActionRuntime rt, NpcPathAction p, float dt)
    {
        if (p.Points.Count == 0) { Advance(rt); return; }
        if (rt.PathIndex >= p.Points.Count) { NativeNpcSpawner.SetMovementAnim(addr, NativeNpcSpawner.MoveAnim.Idle); Advance(rt); return; }

        var pt = p.Points[rt.PathIndex];
        if (MoveToward(addr, new System.Numerics.Vector3(pt.X, pt.Y, pt.Z), SpeedOf(pt.Speed, pt.CustomSpeed), AnimOf(pt.Speed), dt))
            rt.PathIndex++;
    }

    private void StepRotation(nint addr, ActionRuntime rt, float targetRot, float dt)
    {
        if (!float.IsFinite(targetRot)) { Advance(rt); return; }

        float curRot = NativeNpcSpawner.GetRotation(addr);
        if (!AngleClose(curRot, targetRot, 0.06f))
        {
            Move(addr, NativeNpcSpawner.GetPosition(addr), RotateToward(curRot, targetRot, TurnSpeed * dt));
            return;
        }
        Move(addr, NativeNpcSpawner.GetPosition(addr), targetRot);
        Advance(rt);
    }

    // Avance d'un pas vers la cible. Tourne d'abord vers elle, puis translate. True quand arrivé.
    private bool MoveToward(nint addr, System.Numerics.Vector3 target, float speed, NativeNpcSpawner.MoveAnim anim, float dt)
    {
        var cur = NativeNpcSpawner.GetPosition(addr);
        float targetRot = MathF.Atan2(target.X - cur.X, target.Z - cur.Z);
        float curRot = NativeNpcSpawner.GetRotation(addr);

        if (!AngleClose(curRot, targetRot, 0.06f))
        {
            NativeNpcSpawner.SetMovementAnim(addr, anim);
            Move(addr, cur, RotateToward(curRot, targetRot, TurnSpeed * dt));
            return false;
        }

        float dist = System.Numerics.Vector3.Distance(cur, target);
        if (dist >= ArriveEps)
        {
            NativeNpcSpawner.SetMovementAnim(addr, anim);
            float t = MathF.Min(speed * dt / dist, 1f);
            var newPos = System.Numerics.Vector3.Lerp(cur, target, t);
            Move(addr, newPos, targetRot);
            if (System.Numerics.Vector3.Distance(newPos, target) >= ArriveEps) return false;
        }
        Move(addr, target, targetRot);
        return true;
    }

    private static float SpeedOf(NpcMoveSpeed s, float custom) => s switch
    {
        NpcMoveSpeed.Run => RunSpeed,
        NpcMoveSpeed.Custom => custom > 0f ? custom : WalkSpeed,
        _ => WalkSpeed,
    };

    private static NativeNpcSpawner.MoveAnim AnimOf(NpcMoveSpeed s)
        => s == NpcMoveSpeed.Run ? NativeNpcSpawner.MoveAnim.Running : NativeNpcSpawner.MoveAnim.Walking;

    private static void Advance(ActionRuntime rt)
    {
        rt.Index++;
        rt.PathIndex = 0;
        rt.AwaitingEmote = false;
        rt.EmoteElapsed = 0f;
    }

    private static float WrapAngle(float a)
        => float.IsFinite(a) ? StageNpcTransform.WrapAngle(a) : 0f;

    private static bool AngleClose(float a, float b, float eps) => MathF.Abs(WrapAngle(a - b)) < eps;

    private static float RotateToward(float from, float to, float step)
    {
        float diff = WrapAngle(to - from);
        return MathF.Abs(diff) <= step ? to : from + (MathF.Sign(diff) * step);
    }

    public Task AddFromSelfAsync(string sceneId, string displayName) => AddCapturedAsync(sceneId, displayName, includeLive: false);
    public Task AddFromSelfLiveAsync(string sceneId, string displayName) => AddCapturedAsync(sceneId, displayName, includeLive: true);
    public IReadOnlyList<(string Path, string Title)> ListArrScenarios()
        => _arrScenarioFiles.ListLocalScenarios()
            .Select(f => (f.FilePath, string.IsNullOrWhiteSpace(f.Title) ? Path.GetFileNameWithoutExtension(f.FilePath) : f.Title))
            .ToList();

    public async Task<string?> ImportArrScenarioAsync(string path, Action<string>? onCreated = null)
    {
        try
        {
            if (_currentLocation is not { } loc)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NoPlace"), NotificationType.Error));
                return null;
            }

            if (await IsRefusedByGroundAsync(null).ConfigureAwait(false)) return null;

            var parsed = ArrScenarioImporter.Parse(path);
            var title = string.IsNullOrWhiteSpace(parsed.Title) ? Path.GetFileNameWithoutExtension(path) : parsed.Title;
            var scene = _store.CreateScene(loc, title, _currentInteriorTerritoryId);

            scene.Entries = parsed.Npcs.Select(npc => new HousingNpcEntry
            {
                DisplayName = npc.Name,
                Appearance = npc.Appearance,
                X = npc.X,
                Y = npc.Y,
                Z = npc.Z,
                Rotation = npc.Rotation,
                FacePlayer = npc.FacePlayer,
                Actions = npc.Actions,
                Looping = parsed.Looping,
                LoopDelay = parsed.LoopDelay,
            }).ToList();
            _store.SaveChanges();
            onCreated?.Invoke(scene.Id);
            await RefreshLocalScenesAsync().ConfigureAwait(false);

            Logger.LogInformation("Import ARR : {Npcs} PNJ, {Skipped} action(s) ignorée(s)", parsed.Npcs.Count, parsed.SkippedActions);
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"),
                string.Format(Loc.Get("HousingNpc.Notif.ArrImported"), parsed.Npcs.Count), NotificationType.Info));
            return scene.Id;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Import du scénario ARR échoué");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.ImportFailed"), NotificationType.Error));
            return null;
        }
    }

    // Importe un .chara (Anamnesis/Brio/Ktisis) et spawne le PNJ à la position du joueur.
    public async Task AddFromCharaFileAsync(string sceneId, string path)
    {
        try
        {
            if (string.IsNullOrEmpty(sceneId) || FindScene(sceneId) == null)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedScene"), NotificationType.Error));
                return;
            }

            if (!await CanAddHereAsync(sceneId).ConfigureAwait(false)) return;

            var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
            if (transform == null) return;
            var (position, rotation) = transform.Value;

            var (appearance, nickname) = AnamnesisCharaImporter.Parse(path);

            var entry = new HousingNpcEntry
            {
                DisplayName = string.IsNullOrWhiteSpace(nickname) ? Path.GetFileNameWithoutExtension(path) : nickname,
                Appearance = appearance,
                X = position.X,
                Y = position.Y,
                Z = position.Z,
                Rotation = rotation,
            };
            AddEntry(sceneId, entry);
            await ShowAddedEntryAsync(entry, sceneId).ConfigureAwait(false);

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.Added"), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Import .chara échoué");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.ImportFailed"), NotificationType.Error));
        }
    }

    private async Task<(NpcAppearance Appearance, CharacterData? LiveData)?> CaptureAppearanceAsync(
        nint sourceAddr, bool includeLive, (Guid Id, string Name)? glamourerDesign)
    {
        var appearance = await _dalamudUtil.RunOnFrameworkThread(() => NativeNpcSpawner.ReadAppearance(sourceAddr)).ConfigureAwait(false);

        if (glamourerDesign.HasValue)
        {
            var (designData, designAppearance) = await _liveAppearance.CaptureDesignOnSelfAsync(glamourerDesign.Value.Id).ConfigureAwait(false);
            if (designData == null)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.DesignFailed"), NotificationType.Error));
                return null;
            }
            if (designAppearance != null) appearance = designAppearance;
            return (appearance, designData);
        }

        var live = await _liveAppearance.CaptureSelfAsync().ConfigureAwait(false);
        if (live == null)
        {
            Logger.LogWarning("Capture du live data échouée, apparence brute seule conservée");
            return (appearance, null);
        }

        Logger.LogInformation("Capture PNJ : {Mode}", includeLive ? "AVEC les mods" : "SANS les mods");
        return (appearance, includeLive ? live : WithoutMods(live));
    }
    
    public async Task ReplaceEntryAppearanceFromCharaFileAsync(string sceneId, string entryId, string path)
    {
        try
        {
            var entry = FindEntry(sceneId, entryId);
            if (entry == null) return;

            var (appearance, _) = AnamnesisCharaImporter.Parse(path);
            entry.Appearance = appearance;
            entry.LiveData = null;
            PersistScene(sceneId);
            await RespawnEntryAsync(entry, sceneId).ConfigureAwait(false);

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.AppearanceReplaced"), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Remplacement de l'apparence depuis un .chara échoué");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.ImportFailed"), NotificationType.Error));
        }
    }

    public Task ReplaceEntryAppearanceFromSelfAsync(string sceneId, string entryId, bool includeLive)
        => ReplaceEntryAppearanceAsync(sceneId, entryId, includeLive, null);

    public Task ReplaceEntryAppearanceFromDesignAsync(string sceneId, string entryId, Guid designId, string designName)
        => ReplaceEntryAppearanceAsync(sceneId, entryId, true, (designId, designName));
    
    private async Task ReplaceEntryAppearanceAsync(string sceneId, string entryId, bool includeLive,
        (Guid Id, string Name)? glamourerDesign)
    {
        try
        {
            var entry = FindEntry(sceneId, entryId);
            if (entry == null) return;

            var sourceAddr = await _dalamudUtil.RunOnFrameworkThread(_dalamudUtil.GetPlayerPointer).ConfigureAwait(false);
            if (sourceAddr == nint.Zero)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NoPlayer"), NotificationType.Error));
                return;
            }

            var captured = await CaptureAppearanceAsync(sourceAddr, includeLive, glamourerDesign).ConfigureAwait(false);
            if (captured == null) return;

            entry.Appearance = captured.Value.Appearance;
            entry.LiveData = captured.Value.LiveData;
            PersistScene(sceneId);
            await RespawnEntryAsync(entry, sceneId).ConfigureAwait(false);

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.AppearanceReplaced"), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Remplacement de l'apparence du PNJ échoué");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.AddFailed"), NotificationType.Error));
        }
    }

    private async Task RespawnEntryAsync(HousingNpcEntry entry, string sceneId)
    {
        if (entry.IsOff) return;
        if (IsDecorScene(sceneId))
        {
            if (!await TryRespawnShownAsync(entry, sceneId).ConfigureAwait(false))
                await RefreshWantedPreviewAsync(sceneId).ConfigureAwait(false);
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try { await RespawnEntryInternalAsync(entry, sceneId).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task<bool> TryRespawnShownAsync(HousingNpcEntry entry, string sceneId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (TryGetSpawnedAddress(entry.Id) == nint.Zero) return false;
            if (IsDecorScene(sceneId) && !TryGetIdlePreview(sceneId, out _)) return false;
            await RespawnEntryInternalAsync(entry, sceneId).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    private async Task RespawnEntryInternalAsync(HousingNpcEntry entry, string sceneId)
    {
        SpawnedNpc? existing;
        var group = NpcGroupKey.HousingLocal;
        var token = _visit.Token;
        lock (_stateLock)
        {
            existing = FindForEditing(entry.Id);
            if (existing != null)
            {
                group = existing.Group;
                if (!group.IsHousing)
                {
                    if (!_groupScopes.TryGetValue(group, out var scope)) return;
                    token = scope.Token;
                }
                RemoveState(existing);
            }
        }

        if (existing == null && _store.GetScene(sceneId) is null or { HiddenByPlace: true }) return;

        var run = new SpawnRun(group, 1, token);
        Reserve(run);
        try
        {
            if (existing != null) await DespawnAsync([existing]).ConfigureAwait(false);
            bool placed = await SpawnEntryInternalAsync(entry, sceneId, run, files: null).ConfigureAwait(false);
            if (WasCutByLoading(placed ? 1 : 0, 1, run)) MarkLost(run);
        }
        catch (OperationCanceledException) when (run.Cancelled)
        {
            Logger.LogDebug("PNJ retiré pendant qu'il était recréé");
        }
        finally { ReleaseRun(run); }
    }

    // Liste des designs Glamourer (pour l'UI « Capturer depuis Glamourer »).
    public Task<List<(Guid Id, string Name)>> GetGlamourerDesignsAsync() => _liveAppearance.GetDesignsAsync();

    // Capture un PNJ dont l'apparence provient d'un design Glamourer (mods du perso conservés).
    public Task AddFromGlamourerDesignAsync(string sceneId, Guid designId, string designName)
        => AddCapturedAsync(sceneId, string.Empty, includeLive: true, (designId, designName));

    private async Task AddCapturedAsync(string sceneId, string displayName, bool includeLive, (Guid Id, string Name)? glamourerDesign = null)
    {
        try
        {
            if (string.IsNullOrEmpty(sceneId) || FindScene(sceneId) == null)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedScene"), NotificationType.Error));
                return;
            }

            if (!await CanAddHereAsync(sceneId).ConfigureAwait(false)) return;

            var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
            if (transform == null) return;
            var (position, rotation) = transform.Value;
            var playerName = await _dalamudUtil.GetPlayerNameAsync().ConfigureAwait(false);

            var sourceAddr = await _dalamudUtil.RunOnFrameworkThread(_dalamudUtil.GetPlayerPointer).ConfigureAwait(false);
            if (sourceAddr == nint.Zero)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NoPlayer"), NotificationType.Error));
                return;
            }

            var captured = await CaptureAppearanceAsync(sourceAddr, includeLive, glamourerDesign).ConfigureAwait(false);
            if (captured == null) return; // notification déjà publiée

            var (appearance, liveData) = captured.Value;
            var defaultName = glamourerDesign?.Name ?? playerName;
            var entry = new HousingNpcEntry
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? defaultName : displayName,
                Appearance = appearance,
                LiveData = liveData,
                X = position.X,
                Y = position.Y,
                Z = position.Z,
                Rotation = rotation,
            };
            AddEntry(sceneId, entry);
            await ShowAddedEntryAsync(entry, sceneId).ConfigureAwait(false);

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.Added"), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Capture PNJ housing échouée");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.AddFailed"), NotificationType.Error));
        }
    }

    private async Task WipeCurrentRoomAsync()
    {
        var loc = _currentLocation;
        if (loc == null)
        {
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NothingToClear"), NotificationType.Info));
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DespawnHousingInternalAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }

        int removed = _store.ClearForLocation(loc.Value);
        _coveredShares = [];
        Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), string.Format(Loc.Get(OutdoorAreas.IsOutdoor(loc.Value) ? "HousingNpc.Notif.AreaCleared" : "HousingNpc.Notif.RoomCleared"), removed), NotificationType.Info));
    }

    protected override void Dispose(bool disposing)
    {
        // Le despawn a lieu dans StopAsync ; ici on ne fait que relâcher l'état résiduel si le
        // service a été disposé sans passer par l'arrêt du host.
        if (disposing)
        {
            CancelAllGroups(stop: true);
            lock (_stateLock)
            {
                _spawned.Clear();
                _runtimes.Clear();
                _anchors.Clear();
                _movedActors.Clear();
                _poses.Clear();
            }
            // _gate n'est volontairement pas disposé : le service est disposé deux fois (Dalamud +
            // arrêt du IHost) et une opération encore en vol ferait un WaitAsync sur un sémaphore mort.
        }
        base.Dispose(disposing);
    }
}
