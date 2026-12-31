using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using UmbraSync.API.Data.Enum;
using UmbraSync.API.Data.Extensions;
using UmbraSync.API.Dto.Group;
using UmbraSync.API.Dto.Slot;
using UmbraSync.Localization;
using UmbraSync.Modules.Discovery.Services;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using NotificationType = UmbraSync.MareConfiguration.Models.NotificationType;
using UmbraSync.UI.Components;
using UmbraSync.UI.Handlers;

namespace UmbraSync.UI;

public partial class SyncshellAdminUI : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly List<string> _oneTimeInvites = [];
    private readonly PairManager _pairManager;
    private readonly UiSharedService _uiSharedService;
    private readonly SyncshellDiscoveryService? _syncshellDiscoveryService;
    private List<BannedGroupUserDto> _bannedUsers = [];
    private int _multiInvites;
    private string _newPassword;
    private string? _passwordMessage;
    private string? _inviteMessage;
    private string _newAlias;
    private bool _aliasChangeSuccess;
    private string _pendingAlias = string.Empty;
    private Task<List<string>>? _singleInviteTask;
    private Task<List<string>>? _multiInviteTask;
    private Task<List<BannedGroupUserDto>>? _bannedUsersTask;
    private Task<bool>? _capacityTask;
    private Task<bool>? _aliasChangeTask;
    private Task<bool>? _passwordChangeTask;
    private Task<int>? _pruneTestTask;
    private Task<int>? _pruneTask;
    private int _pruneDays = 14;
    private bool _autoDetectStateInitialized;
    private bool _autoDetectStateLoading;
    private bool _autoDetectStateKnown;
    private bool _autoDetectToggleInFlight;
    private bool _autoDetectVisible;
    private bool _autoDetectPasswordDisabled;
    private string? _autoDetectMessage;
    private int _desiredCapacity;
    private int _knownCapacity;
    private string? _capacityMessage;
    private bool _autoDetectDesiredVisibility;
    private int _adDurationHours = 2;
    private AutoDetectMode _adMode = AutoDetectMode.Duration;
    private readonly bool[] _adWeekdays = new bool[7];
    private int _adStartHour = 21;
    private int _adStartMinute = 0;
    private int _adEndHour = 23;
    private int _adEndMinute = 0;
    private string _adTimeZone = "Europe/Paris";
    private List<SlotInfoResponseDto> _slots = [];
    private SlotInfoResponseDto? _selectedSlot = null;
    private string _slotName = string.Empty;
    private string _slotDescription = string.Empty;
    private uint _slotServerId;
    private uint _slotTerritoryId;
    private uint _slotDivisionId;
    private uint _slotWardId;
    private uint _slotPlotId;
    private float _slotX;
    private float _slotY;
    private float _slotZ;
    private bool _slotLoading;
    private bool _slotSaving;
    private enum AdminPage { Members, Bans, Cleanup, Invites, AutoDetect, Slots, Profile, Settings }

    private static readonly int[] PruneDayChoices = [7, 14, 30, 90];
    private static readonly string[] WeekdayKeys = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
    private readonly Func<Pair, GroupFullInfoDto, GroupPairFullInfoDto, DrawGroupPair> _createMemberRow;
    private readonly SideRail _rail = new();
    private readonly Dictionary<string, DrawGroupPair> _rowsByUid = new(StringComparer.Ordinal);
    private readonly List<DrawGroupPair> _staffRows = [];
    private readonly List<DrawGroupPair> _memberRows = [];
    private AdminPage _page = AdminPage.Members;
    private string _memberFilter = string.Empty;
    private string _memberRowsFilter = string.Empty;
    private long _memberRowsTick = -MemberRowsCacheMs;
    private bool _bansRequested;
    private bool _bansFailed;
    private bool _slotLoadFailed;
    private bool _profileContentHidden;
    private GroupProfileDto? _incomingProfile;
    private bool _profileChangedElsewhere;
    private bool _awaitsOwnProfile;
    private bool _profileOutdated;
    private bool _profileRefreshing;
    private const int PendingPermissionsMs = 1000;
    private GroupPermissions? _pendingPermissions;
    private long _pendingPermissionsTick;
    private Task _permissionsTask = Task.CompletedTask;
    private readonly UidDisplayHandler _uidDisplayHandler;
    private AutoDetectSchedule _savedSchedule;
    private bool _savedVisibility;
    private readonly Dictionary<string, string> _timeEdits = new(StringComparer.Ordinal);
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly FileDialogManager _fileDialogManager;
    private readonly UmbraProfileManager _profileManager;
    // Group profile fields
    private bool _profileLoading;
    private bool _profileSaving;
    private bool _profileLoaded;
    private bool _profileLoadFailed;
    private string _profileDescription = string.Empty;
    private string? _profileBorderColor;
    private string? _savedProfileBorderColor;
    private List<string> _profileTags = [];
    private string _newTag = string.Empty;
    private bool _profileNsfw;
    private bool _profileDisabled;
    private byte[] _profileImageBytes = [];
    private byte[] _bannerImageBytes = [];
    private IDalamudTextureWrap? _profileTexture;
    private IDalamudTextureWrap? _bannerTexture;
    private string? _profileMessage;
    private bool _showProfilePreview;
    private DateTime _profileSaveConfirmTime = DateTime.MinValue;
    private string _savedProfileDescription = string.Empty;
    private List<string> _savedProfileTags = [];
    private bool _savedProfileNsfw;
    private bool _savedProfileDisabled;
    private byte[] _savedProfileImageBytes = [];
    private byte[] _savedBannerImageBytes = [];

    public SyncshellAdminUI(ILogger<SyncshellAdminUI> logger, MareMediator mediator, ApiController apiController,
        UiSharedService uiSharedService, PairManager pairManager, SyncshellDiscoveryService? syncshellDiscoveryService,
        GroupFullInfoDto groupFullInfo, PerformanceCollectorService performanceCollectorService,
        DalamudUtilService dalamudUtilService, FileDialogManager fileDialogManager, UmbraProfileManager profileManager, UidDisplayHandler uidDisplayHandler,
        Func<Pair, GroupFullInfoDto, GroupPairFullInfoDto, DrawGroupPair> createMemberRow)
        : base(logger, mediator, string.Format(CultureInfo.CurrentCulture, Loc.Get("SyncshellAdmin.WindowTitle"), groupFullInfo.GroupAliasOrGID) + "###UmbraSyncSyncshellAdmin" + groupFullInfo.GID, performanceCollectorService)
    {
        GroupFullInfo = groupFullInfo;
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _pairManager = pairManager;
        _syncshellDiscoveryService = syncshellDiscoveryService;
        _dalamudUtilService = dalamudUtilService;
        _fileDialogManager = fileDialogManager;
        _profileManager = profileManager;
        _uidDisplayHandler = uidDisplayHandler;
        _createMemberRow = createMemberRow;
        _newPassword = string.Empty;
        _multiInvites = 30;
        _newAlias = groupFullInfo.GroupAlias ?? string.Empty;
        _aliasChangeSuccess = true;
        _autoDetectVisible = groupFullInfo.AutoDetectVisible;
        _autoDetectDesiredVisibility = _savedVisibility = _autoDetectVisible;
        _autoDetectPasswordDisabled = groupFullInfo.PasswordTemporarilyDisabled;
        _desiredCapacity = _knownCapacity = groupFullInfo.MaxUserCount;
        _savedSchedule = CurrentSchedule();
        Mediator.Subscribe<SyncshellAutoDetectStateChanged>(this, OnSyncshellAutoDetectStateChanged);
        Mediator.Subscribe<ConnectedMessage>(this, _ => _profileOutdated = _profileLoaded);
        Mediator.Subscribe<GroupProfileUpdatedMessage>(this, msg =>
        {
            if (string.Equals(msg.Profile.Group?.GID, GroupFullInfo.GID, StringComparison.Ordinal)) _incomingProfile = msg.Profile;
        });
        IsOpen = true;
        SizeConstraints = new WindowSizeConstraints()
        {
            MinimumSize = new(440, 400),
            MaximumSize = new(1200, 2000),
        };
        Size = new Vector2(720, 560);
        SizeCondition = ImGuiCond.FirstUseEver;

        _ = LoadSlotData();
    }

    private bool IsOwner => string.Equals(GroupFullInfo.OwnerUID, _apiController.UID, StringComparison.Ordinal);
    private bool CanManage => IsOwner || GroupFullInfo.GroupUserInfo.IsModerator();
    private int MemberCount => 1 + (_pairManager.GroupPairs.TryGetValue(GroupFullInfo, out var pairs) ? pairs.Count : 0);

    private async Task<bool> RunServerCallAsync(Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Échec d'une action d'administration sur {gid}", GroupFullInfo.GID);
            Mediator.Publish(new NotificationMessage(Text("FailedTitle"), Text("Failed"), NotificationType.Error));
            return false;
        }
    }

    private async Task LoadSlotData()
    {
        _slotLoading = true;
        _slotLoadFailed = false;
        try
        {
            _slots = await _apiController.LoadSlotsForGroup(new(GroupFullInfo.Group)).ConfigureAwait(false) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Impossible de charger les SyncSlots de {gid}", GroupFullInfo.GID);
            _slotLoadFailed = true;
        }
        finally
        {
            _slotLoading = false;
        }
    }

    private async Task DeleteSlotAsync(Guid slotId)
    {
        var request = new SlotUpdateRequestDto { Group = new GroupDto(GroupFullInfo.Group), SlotId = slotId, IsDelete = true };
        if (!await _apiController.SlotUpdate(request).ConfigureAwait(false))
        {
            Mediator.Publish(new NotificationMessage(Text("FailedTitle"), Text("Failed"), NotificationType.Error));
            return;
        }
        await LoadSlotData().ConfigureAwait(false);
        Mediator.Publish(new NotificationMessage(Text("Slot.DeleteSuccessTitle"), Text("Slot.DeleteSuccessMessage"), NotificationType.Success));
    }

    private SlotUpdateRequestDto BuildSlotRequest(Guid slotId, Vector3 position, float radius) => new()
    {
        Group = new GroupDto(GroupFullInfo.Group),
        SlotId = slotId,
        SlotName = _slotName,
        SlotDescription = _slotDescription,
        Location = new SlotLocationDto
        {
            ServerId = _slotServerId,
            TerritoryId = _slotTerritoryId,
            DivisionId = _slotDivisionId,
            WardId = _slotWardId,
            PlotId = _slotPlotId,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Radius = radius,
        },
    };

    private async Task SaveSlotAsync(SlotUpdateRequestDto request)
    {
        _slotSaving = true;
        bool saved = false;
        try
        {
            saved = await _apiController.SlotUpdate(request).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Échec de l'enregistrement d'un SyncSlot de {gid}", GroupFullInfo.GID);
        }

        if (saved)
        {
            await LoadSlotData().ConfigureAwait(false);
            _selectedSlot = null;
            Mediator.Publish(new NotificationMessage(Text("Slot.SaveSuccessTitle"), Text("Slot.SaveSuccessMessage"), NotificationType.Success));
        }
        else
        {
            Mediator.Publish(new NotificationMessage(Text("Slot.SaveErrorTitle"), Text("Slot.SaveErrorMessage"), NotificationType.Error));
        }
        _slotSaving = false;
    }

    // Limite du serveur, qui refuse au-delà sans que l'envoi signale d'erreur.
    private const int MaxProfileImageSide = 4096;
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];

    private async Task LoadPickedImageAsync(string path, Action<byte[], IDalamudTextureWrap?> apply)
    {
        try
        {
            if (new FileInfo(path).Length > 2 * 1024 * 1024)
            {
                _profileMessage = Text("Profile.ImageTooLarge");
                return;
            }
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (!bytes.AsSpan().StartsWith(PngSignature) && !bytes.AsSpan().StartsWith(JpegSignature))
            {
                _profileMessage = Text("Profile.ImageUnreadable");
                return;
            }
            var texture = await _uiSharedService.LoadImageAsync(bytes).ConfigureAwait(false);
            if (texture.Width > MaxProfileImageSide || texture.Height > MaxProfileImageSide)
            {
                texture.Dispose();
                _profileMessage = Text("Profile.ImageDimensions", MaxProfileImageSide);
                return;
            }
            _profileMessage = null;
            apply(bytes, texture);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Image de syncshell illisible");
            _profileMessage = Text("Profile.ImageUnreadable");
        }
    }

    private void SetProfileImage(byte[] bytes, IDalamudTextureWrap? texture)
    {
        if (!IsOpen)
        {
            texture?.Dispose();
            return;
        }
        var previous = _profileTexture;
        _profileTexture = texture;
        _profileImageBytes = bytes;
        previous?.Dispose();
    }

    private void SetBannerImage(byte[] bytes, IDalamudTextureWrap? texture)
    {
        if (!IsOpen)
        {
            texture?.Dispose();
            return;
        }
        var previous = _bannerTexture;
        _bannerTexture = texture;
        _bannerImageBytes = bytes;
        previous?.Dispose();
    }

    public GroupFullInfoDto GroupFullInfo { get; private set; }

    /// <summary>
    /// Récupère les réponses des appels serveur lancés depuis les boutons. Tout passe par ici plutôt
    /// que par un <c>.Result</c> au fil du dessin : un appel au hub peut prendre plusieurs secondes,
    /// et le jeu entier se fige pendant ce temps.
    /// </summary>
    private void ConsumePendingCalls()
    {
        if (UiSharedService.TryConsumeUiTask(ref _singleInviteTask, _logger, out var singleInvite))
        {
            var code = singleInvite?.FirstOrDefault();
            if (!string.IsNullOrEmpty(code)) ImGui.SetClipboardText(code);
            _inviteMessage = Text(string.IsNullOrEmpty(code) ? "Failed" : "Invites.Copied");
        }

        if (UiSharedService.TryConsumeUiTask(ref _multiInviteTask, _logger, out var multiInvites))
        {
            if (multiInvites is { Count: > 0 }) _oneTimeInvites.AddRange(multiInvites);
            else _inviteMessage = Text("Failed");
        }

        if (UiSharedService.TryConsumeUiTask(ref _bannedUsersTask, _logger, out var bans))
        {
            _bansFailed = bans == null;
            if (bans != null) _bannedUsers = bans;
        }

        if (UiSharedService.TryConsumeUiTask(ref _capacityTask, _logger, out var capacityOk))
        {
            _capacityMessage = capacityOk
                ? Loc.Get("SyncshellAdmin.Capacity.Changed")
                : Loc.Get("SyncshellAdmin.Capacity.ChangeFailed");
        }

        if (UiSharedService.TryConsumeUiTask(ref _aliasChangeTask, _logger, out var aliasOk))
        {
            _aliasChangeSuccess = aliasOk;
            if (aliasOk)
            {
                Mediator.Publish(new NotificationMessage(
                    Loc.Get("SyncshellAdmin.Owner.RenameSuccessTitle"),
                    string.Format(CultureInfo.CurrentCulture, Loc.Get("SyncshellAdmin.Owner.RenameSuccessMessage"), _pendingAlias),
                    NotificationType.Success, TimeSpan.FromSeconds(5)));
            }
        }

        if (UiSharedService.TryConsumeUiTask(ref _passwordChangeTask, _logger, out var pwOk))
            _passwordMessage = Text(pwOk ? "Owner.PasswordChanged" : "Owner.ChangePasswordFailed");
    }

    protected override void DrawInternal()
    {
        if (!_pairManager.Groups.TryGetValue(GroupFullInfo.Group, out var groupFullInfo))
        {
            UiSharedService.TextWrapped(Text("Unavailable"));
            return;
        }
        GroupFullInfo = groupFullInfo;
        if (!CanManage)
        {
            UiSharedService.TextWrapped(Text("Unavailable"));
            return;
        }
        if (!_autoDetectToggleInFlight && !_autoDetectStateLoading)
        {
            // Le planning ou un autre gestionnaire a changé la visibilité : l'état est relu, sauf saisie en cours.
            if (_autoDetectVisible != GroupFullInfo.AutoDetectVisible && !HasAutoDetectChanges())
                _autoDetectStateInitialized = false;
            _autoDetectVisible = GroupFullInfo.AutoDetectVisible;
            _autoDetectPasswordDisabled = GroupFullInfo.PasswordTemporarilyDisabled;
        }

        ConsumePendingCalls();

        using var id = ImRaii.PushId("syncshell_admin_" + GroupFullInfo.GID);

        float railWidth = SideRail.WidthFor(ImGui.GetContentRegionAvail().X);
        bool railCollapsed = railWidth < SideRail.ExpandedWidth * ImGuiHelpers.GlobalScale;
        using (var rail = ImRaii.Child("admin-rail", new Vector2(railWidth, 0), false, ImGuiWindowFlags.NoScrollbar))
        {
            if (rail)
            {
                int active = (int)_page;
                _rail.Draw(BuildRail(), ref active, railCollapsed);
                if (_page != (AdminPage)active && (AdminPage)active == AdminPage.Bans) _bansRequested = false;
                _page = (AdminPage)active;
            }
        }

        ImGui.SameLine();
        var separatorStart = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddLine(
            separatorStart,
            separatorStart with { Y = separatorStart.Y + ImGui.GetContentRegionAvail().Y },
            ImGui.GetColorU32(UiSharedService.WithAlpha(UiSharedService.AccentColor, 0.6f)),
            1f * ImGuiHelpers.GlobalScale);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + 6f * ImGuiHelpers.GlobalScale);

        // Un enfant par page : chacune garde sa position de défilement.
        using (var content = ImRaii.Child("admin-content-" + _page, Vector2.Zero, false))
        {
            if (content)
            {
                DrawPageHeader();
                switch (_page)
                {
                    case AdminPage.Members: DrawMembersPage(); break;
                    case AdminPage.Bans: DrawBansPage(); break;
                    case AdminPage.Cleanup: DrawCleanupPage(); break;
                    case AdminPage.Invites: DrawInvitesPage(); break;
                    case AdminPage.AutoDetect: DrawAutoDetectPage(); break;
                    case AdminPage.Slots: DrawSlotsPage(); break;
                    case AdminPage.Profile: DrawProfilePage(); break;
                    case AdminPage.Settings: DrawSettingsPage(); break;
                }
                UiSharedService.EndSectionCard();
            }
        }

        DrawProfilePreview();
    }

    private List<SideRailEntry> BuildRail()
    {
        var entries = new List<SideRailEntry>(11)
        {
            SideRailEntry.Group(Text("Group.Members")),
            Entry(AdminPage.Members, FontAwesomeIcon.Users),
            Entry(AdminPage.Bans, FontAwesomeIcon.Ban),
            Entry(AdminPage.Cleanup, FontAwesomeIcon.Broom),
            SideRailEntry.Group(Text("Group.Access")),
            Entry(AdminPage.Invites, FontAwesomeIcon.Envelope),
        };
        if (_syncshellDiscoveryService != null) entries.Add(Entry(AdminPage.AutoDetect, FontAwesomeIcon.BroadcastTower));
        entries.Add(Entry(AdminPage.Slots, FontAwesomeIcon.MapMarkerAlt));
        entries.Add(SideRailEntry.Group(Text("Group.Syncshell")));
        entries.Add(Entry(AdminPage.Profile, FontAwesomeIcon.IdCard));
        entries.Add(Entry(AdminPage.Settings, FontAwesomeIcon.SlidersH));
        return entries;

        static SideRailEntry Entry(AdminPage page, FontAwesomeIcon icon) => new((int)page, Text("Page." + page), icon);
    }

    private void DrawPageHeader()
    {
        using (UiSharedService.PushFontScale(1.25f))
            ImGui.TextUnformatted(Text("Page." + _page));
        if (_page == AdminPage.Members)
        {
            var count = Text("MemberCount", MemberCount, GroupFullInfo.MaxUserCount);
            ImGui.SameLine();
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(count).X));
            UiSharedService.ColorText(count, ImGuiColors.DalamudGrey);
        }
        ImGuiHelpers.ScaledDummy(4f);
    }

    private async Task LoadGroupProfileAsync()
    {
        _incomingProfile = null;
        try
        {
            var profile = await _apiController.GroupGetProfile(new(GroupFullInfo.Group)).ConfigureAwait(false);
            if (profile != null)
            {
                await ShowProfileAsync(profile).ConfigureAwait(false);
                _profileManager.SetGroupProfile(GroupFullInfo.GID, profile);
            }
            _profileLoaded = true;
            SnapshotProfileState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Impossible de charger le profil de {gid}", GroupFullInfo.GID);
            _profileMessage = Text("Profile.LoadFailed");
            _profileLoadFailed = true;
        }
        finally
        {
            _profileLoading = false;
        }
    }

    private async Task ShowProfileAsync(GroupProfileDto profile)
    {
        var portraitBytes = string.IsNullOrEmpty(profile.ProfileImageBase64) ? [] : Convert.FromBase64String(profile.ProfileImageBase64);
        var bannerBytes = string.IsNullOrEmpty(profile.BannerImageBase64) ? [] : Convert.FromBase64String(profile.BannerImageBase64);
        var portrait = portraitBytes.Length > 0 ? await _uiSharedService.LoadImageOrEmptyAsync(portraitBytes).ConfigureAwait(false) : null;
        var banner = bannerBytes.Length > 0 ? await _uiSharedService.LoadImageOrEmptyAsync(bannerBytes).ConfigureAwait(false) : null;

        _profileDescription = profile.Description ?? string.Empty;
        _profileTags = profile.Tags?.ToList() ?? [];
        _profileNsfw = profile.IsNsfw;
        _profileDisabled = profile.IsDisabled;
        _profileBorderColor = string.IsNullOrEmpty(profile.BorderColor) ? null : profile.BorderColor;
        SetProfileImage(portraitBytes, portrait);
        SetBannerImage(bannerBytes, banner);
        _profileContentHidden = profile.IsDisabled && string.IsNullOrEmpty(profile.Description) && _profileTags.Count == 0
            && portraitBytes.Length == 0 && bannerBytes.Length == 0;
    }

    private void ReceiveProfileUpdate()
    {
        if (_incomingProfile is not { } incoming || !_profileLoaded || _profileSaving) return;

        bool hasUnsavedChanges = HasProfileUnsavedChanges();
        if (_profileChangedElsewhere && hasUnsavedChanges) return;
        bool isOwnSave = _awaitsOwnProfile && HasSavedDetails(incoming);
        if (isOwnSave) _awaitsOwnProfile = false;
        if (hasUnsavedChanges && !isOwnSave && !IsSavedProfile(incoming))
        {
            _profileChangedElsewhere = true;
            return;
        }

        Interlocked.CompareExchange(ref _incomingProfile, null, incoming);
        _profileChangedElsewhere = false;
        if (hasUnsavedChanges || IsSavedProfile(incoming)) return;
        _profileSaving = true;
        _ = ShowIncomingProfileAsync(incoming);
    }

    private void RefreshOutdatedProfile()
    {
        if (!_profileOutdated || _profileRefreshing || _profileSaving) return;
        _profileOutdated = false;
        _profileRefreshing = true;
        _ = RefreshProfileAsync();
    }

    private async Task RefreshProfileAsync()
    {
        try
        {
            await Task.Delay(Random.Shared.Next(2000, 8000)).ConfigureAwait(false);
            var known = _incomingProfile;
            var profile = await _apiController.GroupGetProfile(new(GroupFullInfo.Group)).ConfigureAwait(false);
            if (profile != null) Interlocked.CompareExchange(ref _incomingProfile, profile, known);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Impossible de relire le profil de {gid}", GroupFullInfo.GID);
        }
        finally
        {
            _profileRefreshing = false;
        }
    }

    private async Task ShowIncomingProfileAsync(GroupProfileDto incoming)
    {
        try
        {
            await ShowProfileAsync(incoming).ConfigureAwait(false);
            SnapshotProfileState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Impossible d'afficher le profil modifié de {gid}", GroupFullInfo.GID);
        }
        finally
        {
            _profileSaving = false;
        }
    }

    private bool HasSavedDetails(GroupProfileDto profile)
        => string.Equals(profile.Description ?? string.Empty, _savedProfileDescription, StringComparison.Ordinal)
            && (profile.Tags ?? []).SequenceEqual(_savedProfileTags, StringComparer.Ordinal)
            && profile.IsNsfw == _savedProfileNsfw && profile.IsDisabled == _savedProfileDisabled
            && string.Equals(profile.BorderColor ?? string.Empty, _savedProfileBorderColor ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private bool IsSavedProfile(GroupProfileDto profile)
        => HasSavedDetails(profile)
            && string.Equals(profile.ProfileImageBase64 ?? string.Empty, Convert.ToBase64String(_savedProfileImageBytes), StringComparison.Ordinal)
            && string.Equals(profile.BannerImageBase64 ?? string.Empty, Convert.ToBase64String(_savedBannerImageBytes), StringComparison.Ordinal);

    private async Task SaveGroupProfileAsync()
    {
        _profileSaving = true;
        var overwritten = Interlocked.Exchange(ref _incomingProfile, null);
        _profileChangedElsewhere = false;
        _profileMessage = null;
        // Une image choisie pendant l'envoi ne fait pas partie de ce qui est enregistré.
        var portrait = _profileImageBytes;
        var banner = _bannerImageBytes;
        try
        {
            var dto = new GroupProfileDto
            {
                Group = GroupFullInfo.Group,
                Description = string.IsNullOrWhiteSpace(_profileDescription) ? null : _profileDescription,
                Tags = _profileTags.Count > 0 ? _profileTags.ToArray() : null,
                ProfileImageBase64 = portrait.Length > 0 ? Convert.ToBase64String(portrait) : null,
                BannerImageBase64 = banner.Length > 0 ? Convert.ToBase64String(banner) : null,
                IsNsfw = _profileNsfw,
                IsDisabled = _profileDisabled,
                // Chaîne vide = effacer la couleur : ici l'éditeur connaît l'état complet.
                BorderColor = _profileBorderColor ?? string.Empty,
            };

            await _apiController.GroupSetProfile(dto).ConfigureAwait(false);
            _profileMessage = null;
            SnapshotProfileState();
            _savedProfileImageBytes = portrait;
            _savedBannerImageBytes = banner;
            _profileContentHidden = false;
            _awaitsOwnProfile = true;
            _profileSaveConfirmTime = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _profileMessage = Loc.Get("SyncshellAdmin.Profile.SaveFailed");
            Interlocked.CompareExchange(ref _incomingProfile, overwritten, null);
            _logger.LogWarning(ex, "Failed to save group profile for {gid}", GroupFullInfo.GID);
        }
        finally
        {
            _profileSaving = false;
        }
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct AutoDetectSchedule(AutoDetectMode Mode, int DurationHours, int Weekdays, int Start, int End);

    private AutoDetectSchedule CurrentSchedule()
    {
        if (_adMode == AutoDetectMode.Duration) return new(_adMode, _adDurationHours, 0, 0, 0);
        if (_adMode != AutoDetectMode.Recurring) return new(_adMode, 0, 0, 0, 0);
        int weekdays = 0;
        for (int i = 0; i < _adWeekdays.Length; i++)
            if (_adWeekdays[i]) weekdays |= 1 << i;
        return new(_adMode, 0, weekdays, _adStartHour * 60 + _adStartMinute, _adEndHour * 60 + _adEndMinute);
    }

    private bool HasAutoDetectChanges()
        => _autoDetectDesiredVisibility != _savedVisibility || (_autoDetectDesiredVisibility && CurrentSchedule() != _savedSchedule);

    private async Task EnsureAutoDetectStateAsync(bool force = false)
    {
        if (_syncshellDiscoveryService == null) return;
        try
        {
            var state = await _syncshellDiscoveryService.GetStateAsync(GroupFullInfo.GID, CancellationToken.None).ConfigureAwait(false);
            if (state != null)
            {
                _autoDetectVisible = GroupFullInfo.AutoDetectVisible = state.AutoDetectVisible;
                _autoDetectPasswordDisabled = GroupFullInfo.PasswordTemporarilyDisabled = state.PasswordTemporarilyDisabled;
                // Une programmation reste active hors de ses horaires ; une durée écoulée, elle, est terminée.
                _autoDetectDesiredVisibility = _savedVisibility = state.AutoDetectVisible || state.Mode == AutoDetectMode.Recurring;
                ApplyAutoDetectSchedule(state);
                _savedSchedule = CurrentSchedule();
                if (force || !_autoDetectStateKnown) _autoDetectMessage = null;
                _autoDetectStateKnown = true;
            }
            else
            {
                _autoDetectStateKnown = false;
                _autoDetectMessage = Loc.Get("SyncshellAdmin.AutoDetect.StateFetchFailed");
            }
        }
        catch (Exception ex)
        {
            _autoDetectStateKnown = false;
            _autoDetectMessage = string.Format(CultureInfo.CurrentCulture, Loc.Get("SyncshellAdmin.AutoDetect.RefreshError"), ex.Message);
        }
        finally
        {
            _autoDetectStateLoading = false;
        }
    }

    private async Task SubmitAutoDetectAsync()
    {
        if (_autoDetectToggleInFlight)
        {
            return;
        }

        _autoDetectToggleInFlight = true;
        _autoDetectMessage = null;

        try
        {
            // Determine mode override
            AutoDetectMode? modeOverride = null;
            if (!_autoDetectDesiredVisibility)
            {
                modeOverride = AutoDetectMode.Off;
            }
            else if (_adMode == AutoDetectMode.Fulltime)
            {
                modeOverride = AutoDetectMode.Fulltime;
            }

            // Duration only used when visible and in Duration mode
            int? duration = _autoDetectDesiredVisibility && _adMode == AutoDetectMode.Duration ? _adDurationHours : null;

            // Scheduling fields only if recurring is enabled
            int[]? weekdaysArr = null;
            TimeSpan? start = null;
            TimeSpan? end = null;
            string? tz = null;
            if (_autoDetectDesiredVisibility && _adMode == AutoDetectMode.Recurring)
            {
                List<int> weekdays = new();
                for (int i = 0; i < 7; i++) if (_adWeekdays[i]) weekdays.Add(i);
                weekdaysArr = weekdays.Count > 0 ? weekdays.ToArray() : Array.Empty<int>();
                start = new TimeSpan(_adStartHour, _adStartMinute, 0);
                end = new TimeSpan(_adEndHour, _adEndMinute, 0);
                tz = _adTimeZone;
            }

            var ok = _syncshellDiscoveryService != null && await _syncshellDiscoveryService.SetVisibilityAsync(
                GroupFullInfo.GID,
                _autoDetectDesiredVisibility,
                duration,
                weekdaysArr,
                start,
                end,
                tz,
                CancellationToken.None,
                modeOverride).ConfigureAwait(false);

            if (!ok)
            {
                _autoDetectMessage = Loc.Get("SyncshellAdmin.AutoDetect.SubmitFailed");
                return;
            }

            await EnsureAutoDetectStateAsync(true).ConfigureAwait(false);
            _autoDetectMessage = _autoDetectDesiredVisibility
                ? Loc.Get("SyncshellAdmin.AutoDetect.VisibleOn")
                : Loc.Get("SyncshellAdmin.AutoDetect.VisibleOff");
        }
        catch (Exception ex)
        {
            _autoDetectMessage = string.Format(CultureInfo.CurrentCulture, Loc.Get("SyncshellAdmin.AutoDetect.SubmitError"), ex.Message);
        }
        finally
        {
            _autoDetectToggleInFlight = false;
        }
    }

    private void ResetAutoDetectScheduleFields()
    {
        _adMode = AutoDetectMode.Duration;
        _adDurationHours = 2;
        Array.Clear(_adWeekdays);
        _adStartHour = 21;
        _adStartMinute = 0;
        _adEndHour = 23;
        _adEndMinute = 0;
        _adTimeZone = "Europe/Paris";
    }

    private void ApplyAutoDetectSchedule(SyncshellDiscoveryStateDto state)
    {
        // Use Mode from server if available, otherwise infer
        if (state.Mode.HasValue)
        {
            if (state.Mode.Value == AutoDetectMode.Fulltime)
            {
                _adMode = AutoDetectMode.Fulltime;
                return;
            }
            else if (state.Mode.Value == AutoDetectMode.Off)
            {
                ResetAutoDetectScheduleFields();
                return;
            }
        }

        var hasServerSchedule = state.DisplayDurationHours.HasValue
            || (state.ActiveWeekdays != null && state.ActiveWeekdays.Length > 0)
            || !string.IsNullOrWhiteSpace(state.TimeStartLocal)
            || !string.IsNullOrWhiteSpace(state.TimeEndLocal)
            || !string.IsNullOrWhiteSpace(state.TimeZone);

        if (!hasServerSchedule)
        {
            // No schedule and no explicit mode: if visible, assume Fulltime; otherwise reset
            if (state.AutoDetectVisible)
            {
                _adMode = AutoDetectMode.Fulltime;
            }
            else
            {
                ResetAutoDetectScheduleFields();
            }
            return;
        }

        if (state.DisplayDurationHours.HasValue)
        {
            _adDurationHours = Math.Clamp(state.DisplayDurationHours.Value, 1, 240);
        }

        var isRecurring = state.ActiveWeekdays != null && state.ActiveWeekdays.Length > 0;
        _adMode = isRecurring ? AutoDetectMode.Recurring : AutoDetectMode.Duration;
        Array.Clear(_adWeekdays);
        if (state.ActiveWeekdays != null)
        {
            foreach (var day in state.ActiveWeekdays)
            {
                if (day >= 0 && day < _adWeekdays.Length) _adWeekdays[day] = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(state.TimeStartLocal) && TimeSpan.TryParse(state.TimeStartLocal, CultureInfo.InvariantCulture, out var start))
        {
            _adStartHour = Math.Clamp(start.Hours, 0, 23);
            _adStartMinute = Math.Clamp(start.Minutes, 0, 59);
        }
        if (!string.IsNullOrWhiteSpace(state.TimeEndLocal) && TimeSpan.TryParse(state.TimeEndLocal, CultureInfo.InvariantCulture, out var end))
        {
            _adEndHour = Math.Clamp(end.Hours, 0, 23);
            _adEndMinute = Math.Clamp(end.Minutes, 0, 59);
        }
        if (!string.IsNullOrWhiteSpace(state.TimeZone))
        {
            _adTimeZone = state.TimeZone!;
        }
    }

    private void OnSyncshellAutoDetectStateChanged(SyncshellAutoDetectStateChanged msg)
    {
        if (!string.Equals(msg.Gid, GroupFullInfo.GID, StringComparison.OrdinalIgnoreCase)) return;
        if (_autoDetectToggleInFlight || HasAutoDetectChanges()) return;
        if (msg.Visible == _autoDetectVisible && msg.PasswordTemporarilyDisabled == _autoDetectPasswordDisabled) return;
        _autoDetectStateInitialized = false;
    }

    private async Task RestoreProfileAsync()
    {
        _profileSaving = true;
        try
        {
            _profileDescription = _savedProfileDescription;
            _profileTags = [.. _savedProfileTags];
            _profileNsfw = _savedProfileNsfw;
            _profileDisabled = _savedProfileDisabled;
            _profileBorderColor = _savedProfileBorderColor;
            _profileMessage = null;
            if (!ReferenceEquals(_profileImageBytes, _savedProfileImageBytes))
            {
                var bytes = _savedProfileImageBytes;
                SetProfileImage(bytes, bytes.Length > 0 ? await _uiSharedService.LoadImageOrEmptyAsync(bytes).ConfigureAwait(false) : null);
            }
            if (!ReferenceEquals(_bannerImageBytes, _savedBannerImageBytes))
            {
                var bytes = _savedBannerImageBytes;
                SetBannerImage(bytes, bytes.Length > 0 ? await _uiSharedService.LoadImageOrEmptyAsync(bytes).ConfigureAwait(false) : null);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Impossible de rétablir le profil de {gid}", GroupFullInfo.GID);
        }
        finally
        {
            _profileSaving = false;
        }
    }

    private void SnapshotProfileState()
    {
        _savedProfileDescription = _profileDescription;
        _savedProfileTags = [.. _profileTags];
        _savedProfileNsfw = _profileNsfw;
        _savedProfileDisabled = _profileDisabled;
        _savedProfileBorderColor = _profileBorderColor;
        _savedProfileImageBytes = _profileImageBytes;
        _savedBannerImageBytes = _bannerImageBytes;
    }

    private bool HasProfileUnsavedChanges()
    {
        if (!string.Equals(_profileDescription, _savedProfileDescription, StringComparison.Ordinal))
            return true;
        if (_profileNsfw != _savedProfileNsfw || _profileDisabled != _savedProfileDisabled)
            return true;
        if (!string.Equals(_profileBorderColor, _savedProfileBorderColor, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!_profileImageBytes.SequenceEqual(_savedProfileImageBytes))
            return true;
        if (!_bannerImageBytes.SequenceEqual(_savedBannerImageBytes))
            return true;
        if (_profileTags.Count != _savedProfileTags.Count)
            return true;
        for (int i = 0; i < _profileTags.Count; i++)
        {
            if (!string.Equals(_profileTags[i], _savedProfileTags[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void DrawProfilePreview()
    {
        if (!_showProfilePreview) return;

        var previewTitle = string.Format(CultureInfo.CurrentCulture, Loc.Get("SyncshellAdmin.Profile.PreviewTitle"), GroupFullInfo.GroupAliasOrGID);
        ImGui.SetNextWindowSize(new Vector2(420, 500) * ImGuiHelpers.GlobalScale, ImGuiCond.FirstUseEver);
        WindowOverlap.PushTitleBarColors(previewTitle);
        if (ImGui.Begin(previewTitle, ref _showProfilePreview))
        {
            WindowOverlap.DrawForCurrentWindow();
            UiSharedService.DrawWindowGlass();
            float availWidth = ImGui.GetContentRegionAvail().X;

            if (_bannerTexture != null && _bannerImageBytes.Length > 0)
            {
                float bannerHeight = availWidth * (260f / 840f);
                float bannerRounding = 10f * ImGuiHelpers.GlobalScale;
                var bannerDrawList = ImGui.GetWindowDrawList();
                var bannerMin = ImGui.GetCursorScreenPos();
                var bannerMax = new Vector2(bannerMin.X + availWidth, bannerMin.Y + bannerHeight);
                bannerDrawList.AddImageRounded(
                    _bannerTexture.Handle, bannerMin, bannerMax,
                    Vector2.Zero, Vector2.One,
                    ImGui.ColorConvertFloat4ToU32(Vector4.One), bannerRounding);
                ImGui.Dummy(new Vector2(availWidth, bannerHeight));
                ImGuiHelpers.ScaledDummy(6);
            }

            UiSharedService.DrawCard("preview-hero", () =>
            {
                float imgSize = 80f * ImGuiHelpers.GlobalScale;
                float imgRounding = 10f * ImGuiHelpers.GlobalScale;

                if (_profileTexture != null && _profileImageBytes.Length > 0)
                {
                    var cardDrawList = ImGui.GetWindowDrawList();
                    var imgMin = ImGui.GetCursorScreenPos();
                    var imgMax = new Vector2(imgMin.X + imgSize, imgMin.Y + imgSize);
                    cardDrawList.AddImageRounded(
                        _profileTexture.Handle, imgMin, imgMax,
                        Vector2.Zero, Vector2.One,
                        ImGui.ColorConvertFloat4ToU32(Vector4.One), imgRounding);
                    ImGui.Dummy(new Vector2(imgSize, imgSize));
                    ImGui.SameLine();
                }

                ImGui.BeginGroup();
                using (_uiSharedService.UidFont.Push())
                {
                    UiSharedService.ColorText(GroupFullInfo.GroupAliasOrGID, UiSharedService.AccentColor);
                }
                if (_profileNsfw)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(UiSharedService.ThemeDestructive, "NSFW");
                }
                if (_profileTags.Count > 0)
                {
                    foreach (var tag in _profileTags)
                    {
                        ImGui.SameLine();
                        ImGui.TextColored(ImGuiColors.DalamudGrey, tag);
                    }
                }
                ImGui.EndGroup();
            }, stretchWidth: true);

            ImGuiHelpers.ScaledDummy(4);

            if (!string.IsNullOrWhiteSpace(_profileDescription))
            {
                UiSharedService.DrawCard("preview-desc", () =>
                {
                    UiSharedService.ColorText(Loc.Get("SyncshellAdmin.Profile.Description"), UiSharedService.AccentColor);
                    ImGuiHelpers.ScaledDummy(2);
                    float wrapWidth = ImGui.GetContentRegionAvail().X;
                    ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + wrapWidth);
                    using (_uiSharedService.GameFont.Push())
                    {
                        ImGui.TextUnformatted(_profileDescription);
                    }
                    ImGui.PopTextWrapPos();
                }, stretchWidth: true);
            }
        }
        ImGui.End();
        WindowOverlap.PopTitleBarColors();
    }

    public override void OnClose()
    {
        _profileTexture?.Dispose();
        _profileTexture = null;
        _bannerTexture?.Dispose();
        _bannerTexture = null;
        Mediator.Publish(new RemoveWindowMessage(this));
    }
}