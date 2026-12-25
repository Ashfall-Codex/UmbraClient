using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.McdfShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Modules.Housing.UI;
using UmbraSync.Modules.Rp.Services;
using UmbraSync.Modules.Rp.UI;
using UmbraSync.PlayerData.Factories;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.CharaData.Models;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.UI.Components;
using UmbraSync.Utils;
using UmbraSync.WebAPI.SignalR;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi : WindowMediatorSubscriberBase
{
    private const int maxPoses = 10;
    private readonly CharaDataManager _charaDataManager;
    private readonly CharaDataNearbyManager _charaDataNearbyManager;
    private readonly CharaDataConfigService _configService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly FileDialogManager _fileDialogManager;
    private readonly PairManager _pairManager;
    private readonly CharaDataGposeTogetherManager _charaDataGposeTogetherManager;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiSharedService;
    private readonly McdfShareManager _mcdfShareManager;
    private readonly UmbraConfigService _mareConfigService;
    private readonly HousingShareManager? _housingShareManager_housing;
    private readonly HousingFurnitureScanner? _housingScanner;
    private readonly HousingNpcScenarioService? _housingNpcScenarioService;
    private readonly HousingOwnershipService? _housingOwnershipService;
    private readonly StageShareManager? _stageShareManager;
    private readonly DecorCatalogManager? _decorCatalogManager;
    private readonly DecorNpcService? _decorNpcService;
    private readonly RpJournalService? _rpJournal;
    private readonly DecorReportPopupHandler? _decorReportPopup;
    private readonly HousingScenarioManager? _housingScenarioManager;
    private CancellationTokenSource? _closalCts = new();
    private bool _disableUI = false;
    private CancellationTokenSource? _disposalCts = new();
    private string _exportDescription = string.Empty;
    private UfcQuality _exportQuality = UfcQuality.Standard;
    private bool _filterPoseOnly = false;
    private bool _filterWorldOnly = false;
    private string _gposeTarget = string.Empty;
    private bool _hasValidGposeTarget;
    private readonly PolledUiValue<(bool CanApply, string TargetName)> _gposeTargetPoll;
    private readonly PolledUiValue<nint> _gposeTargetAddressPoll;
    private bool _isHandlingSelf = false;
    private PoseEntryExtended? _nearbyHovered;
    private bool _readExport;
    private string _selectedDtoId = string.Empty;
    private string SelectedDtoId
    {
        get => _selectedDtoId;
        set
        {
            if (!string.Equals(_selectedDtoId, value, StringComparison.Ordinal))
            {
                _charaDataManager.UploadTask = null;
                _selectedDtoId = value;
            }

        }
    }

    private static string SanitizeFileName(string? candidate, string fallback)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        if (string.IsNullOrWhiteSpace(candidate)) return fallback;

        var sanitized = new string(candidate.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray()).Trim('_');
        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }
    private string _selectedSpecificUserIndividual = string.Empty;
    private string _selectedSpecificGroupIndividual = string.Empty;
    private string _specificIndividualAdd = string.Empty;
    private string _specificGroupAdd = string.Empty;
    private bool _liveGroupMode;

    private string? _openComboHybridId = null;
    private (string Id, string? Alias, string AliasOrId, string? Note)[]? _openComboHybridEntries = null;
    private bool _comboHybridUsedLastFrame = false;
    private enum HubPage
    {
        GposeTogether,
        QuestSync,
        GposeActors,
        NearbyPoses,
        Library,
        Indoor,
        Outdoor,
        DecorCatalog,
    }

    private readonly SideRail _hubRail = new();
    private HubPage _hubPage = HubPage.Library;
    private bool _mcdfShareInitialized;
    private List<LocalMcdfEntry> _localMcdfFiles = [];
    private DateTime _localMcdfScanTime = DateTime.MinValue;
    private readonly HashSet<string> _collapsedMcdfFolders = [];
    private string _mcdfShareTargetName = string.Empty;
    private string _mcdfNewFolderName = string.Empty;
    private bool _mcdfShowNewFolderInput;
    private UmbraSync.API.Dto.McdfShare.McdfShareEntryDto? _mcdfDownloadEntry;
    private string _mcdfDownloadFolder = string.Empty;
    private string _mcdfDownloadNewFolder = string.Empty;
    private bool _mcdfOpenDownloadPopup;

    private sealed record LocalMcdfEntry(string FilePath, string FileName, string Description, long FileSize, DateTime LastModified, string SubFolder);
    private string _mcdfShareDescription = string.Empty;
    private readonly List<string> _mcdfShareAllowedIndividuals = new();
    private readonly List<string> _mcdfShareAllowedSyncshells = new();
    private string _mcdfShareIndividualDropdownSelection = string.Empty;
    private string _mcdfShareIndividualInput = string.Empty;
    private string _mcdfShareSyncshellDropdownSelection = string.Empty;
    private string _mcdfShareSyncshellInput = string.Empty;
    private int _mcdfShareExpireDays;
    private bool _mcdfShareOpen;
    private string _mcdfShareSourceId = string.Empty;
    private bool _mcdfShareSourceIsLocal;
    private bool _mcdfShareAllowDownload;
    private readonly UmbraProfileManager _umbraProfileManager;
    private readonly ApiController _apiController;
    private readonly PairFactory _pairFactory;
    private Pair? _selfPair;
    private const int MaxParsedHonorifics = 256;
    private static readonly TimeSpan OwnHonorificRefreshInterval = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, (string Title, Vector4 Color)?> _parsedHonorifics = new(StringComparer.Ordinal);
    private volatile string? _ownHonorificBase64;
    private DateTime _nextOwnHonorificRefresh = DateTime.MinValue;
    private string _profileBrowserSearch = string.Empty;
    private int _profilesSubTab;
    private const int ProfilesTabMine = 1;
    private const int ProfilesTabOthers = 2;
    private bool _clearProfileCacheConfirmShown;
    private readonly Dictionary<string, float> _profileCardHeights = new(StringComparer.Ordinal);

    public CharaDataHubUi(ILogger<CharaDataHubUi> logger, MareMediator mediator, PerformanceCollectorService performanceCollectorService,
                         CharaDataManager charaDataManager, CharaDataNearbyManager charaDataNearbyManager, CharaDataConfigService configService,
                         UiSharedService uiSharedService, ServerConfigurationManager serverConfigurationManager,
                         DalamudUtilService dalamudUtilService, FileDialogManager fileDialogManager, PairManager pairManager,
                         CharaDataGposeTogetherManager charaDataGposeTogetherManager, McdfShareManager mcdfShareManager,
                         UmbraProfileManager umbraProfileManager, UmbraConfigService mareConfigService,
                         ApiController apiController, PairFactory pairFactory,
                         HousingShareManager? housingShareManager = null, HousingFurnitureScanner? housingScanner = null,
                         HousingNpcScenarioService? housingNpcScenarioService = null,
                         HousingScenarioManager? housingScenarioManager = null,
                         HousingOwnershipService? housingOwnershipService = null,
                         StageShareManager? stageShareManager = null,
                         DecorCatalogManager? decorCatalogManager = null,
                         DecorReportPopupHandler? decorReportPopup = null,
                         RpJournalService? rpJournalService = null,
                         DecorNpcService? decorNpcService = null,
                         PlaceManager? placeManager = null,
                         HousingLoads? housingLoads = null,
                         VisitShareSource? visitShares = null,
                         ArrivalOfferService? arrivalOffers = null,
                         VisitDisplays? visitDisplays = null,
                         PlaceTitleService? placeTitles = null)
        : base(logger, mediator, $"{Loc.Get("CharaDataHub.WindowTitle")}###UmbraCharaDataUI", performanceCollectorService)
    {
        SetWindowSizeConstraints();

        _charaDataManager = charaDataManager;
        _charaDataNearbyManager = charaDataNearbyManager;
        _configService = configService;
        _uiSharedService = uiSharedService;
        _serverConfigurationManager = serverConfigurationManager;
        _dalamudUtilService = dalamudUtilService;

        // La cible GPose était relue en bloquant le thread de rendu à chaque frame.
        _gposeTargetPoll = new PolledUiValue<(bool, string)>(
            () => _charaDataManager.CanApplyInGpose(),
            TimeSpan.FromMilliseconds(200),
            (false, string.Empty));
        // Celui-ci était relu une fois par acteur GPose et par frame.
        _gposeTargetAddressPoll = new PolledUiValue<nint>(
            async () => (await _dalamudUtilService.GetGposeTargetGameObjectAsync().ConfigureAwait(false))?.Address ?? nint.Zero,
            TimeSpan.FromMilliseconds(200),
            nint.Zero);
        _housingLocationPoll = new PolledUiValue<LocationInfo>(
            () => _dalamudUtilService.GetMapDataAsync(),
            TimeSpan.FromMilliseconds(500),
            default);
        _fileDialogManager = fileDialogManager;
        _pairManager = pairManager;
        _charaDataGposeTogetherManager = charaDataGposeTogetherManager;
        _mcdfShareManager = mcdfShareManager;
        _mareConfigService = mareConfigService;
        _housingShareManager_housing = housingShareManager;
        _housingScanner = housingScanner;
        _housingNpcScenarioService = housingNpcScenarioService;
        _housingScenarioManager = housingScenarioManager;
        _housingOwnershipService = housingOwnershipService;
        _stageShareManager = stageShareManager;
        _decorCatalogManager = decorCatalogManager;
        _decorReportPopup = decorReportPopup;
        _decorNpcService = decorNpcService;
        _placeManager = placeManager;
        _housingLoads = housingLoads;
        _visitShares = visitShares;
        _arrivalOffers = arrivalOffers;
        _visitDisplays = visitDisplays;
        _placeTitles = placeTitles;
        _rpJournal = rpJournalService;
        _umbraProfileManager = umbraProfileManager;
        _apiController = apiController;
        _pairFactory = pairFactory;
        Mediator.Subscribe<GposeStartMessage>(this, (_) => IsOpen |= _configService.Current.OpenMareHubOnGposeStart);
        Mediator.Subscribe<OpenCharaDataHubWithFilterMessage>(this, (msg) =>
        {
            IsOpen = true;
            OpenLibraryReceived(msg.UserData);
        });
        Mediator.Subscribe<ConnectedMessage>(this, (_) =>
        {
            _libraryFetchAfter = DateTime.UtcNow.AddMilliseconds(Random.Shared.Next(2000, 8000));
            _mcdfShareManager.EnsureSubscribed();
            _mcdfShareManager.StartKeySession();

            if (_mareConfigService.Current.AutoFetchMcdfOnConnect)
                _mcdfShareManager.StartBackgroundPolling();
        });
        Mediator.Subscribe<DisconnectedMessage>(this, (_) =>
        {
            _mcdfShareInitialized = false;
            _placesInitialized = false;
            _mcdfShareManager.StopBackgroundPolling();
        });
        if (_placeManager != null)
            Mediator.Subscribe<OpenStagesHubMessage>(this, (msg) =>
            {
                _ = OpenPlacesHubAsync();
            });
        if (_arrivalOffers != null) Mediator.Subscribe<OpenArrivalHubMessage>(this, OpenArrivalHub);
        InitQuestSyncSubscriptions();
    }

    public string CharaName(string name)
    {
        if (_configService.Current.AbbreviateCharaNames)
        {
            var split = name.Split(" ");
            return split[0].First() + ". " + split[1].First() + ".";
        }

        return name;
    }

    public override void OnClose()
    {
        if (_disableUI)
        {
            IsOpen = true;
            return;
        }

        try
        {
            _closalCts?.Cancel();
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogTrace(ex, "Attempted to cancel CharaDataHubUi close token after disposal");
        }
        EnsureFreshCts(ref _closalCts);
        SelectedDtoId = string.Empty;
        _charaDataNearbyManager.ComputeNearbyData = false;
        _openComboHybridId = null;
        _openComboHybridEntries = null;
    }

    public override void OnOpen()
    {
        EnsureFreshCts(ref _closalCts);
        _placesInitialized = false;
        ResetDecorNpcConsent();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _mcdfShareManager.StopBackgroundPolling();
            CancelAndDispose(ref _closalCts);
            CancelAndDispose(ref _disposalCts);
            _selfPair?.Dispose();
            _selfPair = null;
            _decorCropEditor?.Dispose();
            _decorCropEditor = null;
            _decorPublishPreviewTexture?.Dispose();
            _decorPublishPreviewTexture = null;
        }

        base.Dispose(disposing);
    }

    protected override void DrawInternal()
    {
        DrawHubContent();
    }

    public void DrawInline()
    {
        using (ImRaii.PushId("CharaDataHubInline"))
        {
            DrawHubContent();
        }
    }

    private void DrawHubContent()
    {
        if (!_comboHybridUsedLastFrame)
        {
            _openComboHybridId = null;
            _openComboHybridEntries = null;
        }
        _comboHybridUsedLastFrame = false;
        MarkPlaceTitleCovered();

        _disableUI = !(_charaDataManager.UiBlockingComputation?.IsCompleted ?? true);
        (_hasValidGposeTarget, _gposeTarget) = _gposeTargetPoll.Poll(_logger);

        bool inGpose = _uiSharedService.IsInGpose;
        _isHandlingSelf = _charaDataManager.HandledCharaData.Any(c => c.Value.IsSelf);
        if (inGpose ? !IsGposePage(_hubPage) : _hubPage == HubPage.GposeActors) _hubPage = HubPage.Library;
        if (_isHandlingSelf && IsCreationPage(_hubPage)) _hubPage = HubPage.Library;

        if (!_charaDataManager.BrioAvailable && (inGpose || _hubPage is HubPage.GposeTogether or HubPage.NearbyPoses))
        {
            ImGuiHelpers.ScaledDummy(3);
            UiSharedService.DrawGroupedCenteredColorText(Loc.Get("CharaDataHub.BrioRequired"), UiSharedService.AccentColor);
            UiSharedService.DistanceSeparator();
        }

        using var disabled = ImRaii.Disabled(_disableUI);

        _charaDataNearbyManager.ComputeNearbyData = _hubPage == HubPage.NearbyPoses;

        float railWidth = SideRail.WidthFor(ImGui.GetContentRegionAvail().X);
        bool railCollapsed = railWidth < SideRail.ExpandedWidth * ImGuiHelpers.GlobalScale;

        using (var rail = ImRaii.Child("hub-rail", new Vector2(railWidth, 0), false, ImGuiWindowFlags.NoScrollbar))
        {
            if (rail)
            {
                int active = (int)_hubPage;
                _hubRail.Draw(BuildHubRail(inGpose), ref active, railCollapsed);
                _hubPage = (HubPage)active;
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

        using (var content = ImRaii.Child("hub-content", Vector2.Zero, false))
        {
            if (content)
            {
                if (inGpose) DrawGposeTargetBar();
                else DrawApplicationProgress();
                DrawHubPage(_hubPage);
                UiSharedService.EndSectionCard();
            }
        }

        SetWindowSizeConstraints(inGpose && !IsLibraryEditorOpen);
    }

    private static bool IsGposePage(HubPage page)
        => page is HubPage.GposeTogether or HubPage.GposeActors or HubPage.NearbyPoses or HubPage.Library;

    private static bool IsCreationPage(HubPage page)
        => page is HubPage.Indoor or HubPage.Outdoor or HubPage.DecorCatalog;

    private List<SideRailEntry> BuildHubRail(bool inGpose)
    {
        var entries = new List<SideRailEntry>(12)
        {
            SideRailEntry.Group(Loc.Get("CharaDataHub.Nav.Group.Characters")),
            Page(HubPage.Library, "CharaDataHub.Nav.Library", FontAwesomeIcon.BookOpen),
        };
        if (inGpose) entries.Add(Page(HubPage.GposeActors, "CharaDataHub.Nav.Actors", FontAwesomeIcon.UserFriends));
        entries.Add(Page(HubPage.NearbyPoses, "CharaDataHub.Tab.PosesNearby", FontAwesomeIcon.MapMarkerAlt));

        if (!inGpose && _placeManager != null)
        {
            entries.Add(SideRailEntry.Group(Loc.Get("CharaDataHub.Nav.Group.Places")));
            entries.Add(Page(HubPage.Indoor, "CharaDataHub.Nav.Indoor", PlaceIcon(PlaceKind.Indoor), creation: true));
            entries.Add(Page(HubPage.Outdoor, "CharaDataHub.Nav.Outdoor", PlaceIcon(PlaceKind.Outdoor), creation: true));
            if (_decorCatalogManager != null)
                entries.Add(Page(HubPage.DecorCatalog, "CharaDataHub.Nav.DecorCatalog", FontAwesomeIcon.Store, creation: true));
        }

        entries.Add(SideRailEntry.Group(Loc.Get("CharaDataHub.Nav.Group.Together")));
        entries.Add(Page(HubPage.GposeTogether, "CharaDataHub.Nav.GposeTogether", FontAwesomeIcon.Camera));
        if (!inGpose) entries.Add(Page(HubPage.QuestSync, "CharaDataHub.Nav.Quests", FontAwesomeIcon.Scroll));
        return entries;
    }

    private SideRailEntry Page(HubPage page, string labelKey, FontAwesomeIcon icon, bool creation = false)
        => new((int)page, Loc.Get(labelKey), icon, !(creation && _isHandlingSelf),
            creation ? Loc.Get("CharaDataHub.CreationDisabledTooltip") : null);

    private void DrawHubPage(HubPage page)
    {
        using var disabled = ImRaii.Disabled(IsCreationPage(page) && _isHandlingSelf);

        switch (page)
        {
            case HubPage.GposeTogether:
                DrawGposeTogether();
                break;
            case HubPage.QuestSync:
                DrawQuestSync();
                break;
            case HubPage.GposeActors:
                using (ImRaii.PushId("gposeControls"))
                    DrawGposeControls();
                break;
            case HubPage.NearbyPoses:
                using (ImRaii.PushId("nearbyPoseControls"))
                    DrawNearbyPoses();
                break;
            case HubPage.Library:
                using (ImRaii.PushId("library"))
                    DrawLibraryPage();
                break;
            case HubPage.Indoor:
                using (ImRaii.PushId("indoor"))
                    DrawPlacesPage(PlaceKind.Indoor);
                break;
            case HubPage.Outdoor:
                using (ImRaii.PushId("outdoor"))
                    DrawPlacesPage(PlaceKind.Outdoor);
                break;
            case HubPage.DecorCatalog:
                using (ImRaii.PushId("decorCatalog"))
                    DrawDecorCatalogPage();
                break;
        }
    }

    private void DrawFavorite(string id, string? defaultDescription = null)
    {
        bool isFavorite = _configService.Current.FavoriteCodes.TryGetValue(id, out var favorite);
        if (_configService.Current.FavoriteCodes.ContainsKey(id))
        {
            _uiSharedService.IconText(FontAwesomeIcon.Star, ImGuiColors.ParsedGold);
            UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.Favorite.CustomDesc"), favorite?.CustomDescription ?? string.Empty) + UiSharedService.TooltipSeparator
                + Loc.Get("CharaDataHub.Apply.Favorite.RemoveTooltip"));
        }
        else
        {
            _uiSharedService.IconText(FontAwesomeIcon.Star, ImGuiColors.DalamudGrey);
            UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Apply.Favorite.AddTooltip"));
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            if (isFavorite) _configService.Current.FavoriteCodes.Remove(id);
            else _configService.Current.FavoriteCodes[id] = new() { CustomDescription = defaultDescription ?? string.Empty };
            _configService.Save();
        }
    }

    private void DrawGposeControls()
    {
        UiSharedService.BeginSectionCard(Loc.Get("CharaDataHub.Apply.GposeActors.Title"), FontAwesomeIcon.UserFriends);
        ImGuiHelpers.ScaledDummy(5);
        using var indent = ImRaii.PushIndent(10f);

        foreach (var actor in _dalamudUtilService.GetGposeCharactersFromObjectTable())
        {
            if (actor == null) continue;
            using var actorId = ImRaii.PushId(actor.Name.TextValue);
            UiSharedService.DrawGrouped(() =>
            {
                if (_uiSharedService.IconButton(FontAwesomeIcon.Crosshairs))
                {
                    unsafe
                    {
                        _dalamudUtilService.GposeTarget = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address;
                    }
                }
                ImGui.SameLine();
                UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.GposeActors.TargetTooltip"), CharaName(actor.Name.TextValue)));
                ImGui.AlignTextToFramePadding();
                var pos = ImGui.GetCursorPosX();
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.HealerGreen, actor.Address == _gposeTargetAddressPoll.Poll(_logger)))
                {
                    ImGui.TextUnformatted(CharaName(actor.Name.TextValue));
                }
                ImGui.SameLine(250);
                var handled = _charaDataManager.HandledCharaData.GetValueOrDefault(actor.Name.TextValue);
                using (ImRaii.Disabled(handled == null))
                {
                    _uiSharedService.IconText(FontAwesomeIcon.InfoCircle);
                    var id = string.IsNullOrEmpty(handled?.MetaInfo.Uploader.UID) ? handled?.MetaInfo.Id : handled.MetaInfo.FullId;
                    UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.GposeActors.AppliedDataTooltip"), id ?? Loc.Get("CharaDataHub.Apply.GposeActors.NoData")));

                    ImGui.SameLine();
                    // maybe do this better, check with brio for handled charas or sth
                    using (ImRaii.Disabled(!actor.Name.TextValue.StartsWith("Brio ", StringComparison.Ordinal)))
                    {
                        if (_uiSharedService.IconButton(FontAwesomeIcon.Trash))
                        {
                            _charaDataManager.RemoveChara(actor.Name.TextValue);
                        }
                        UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.GposeActors.RemoveTooltip"), CharaName(actor.Name.TextValue)));
                    }
                    ImGui.SameLine();
                    if (_uiSharedService.IconButton(FontAwesomeIcon.Undo))
                    {
                        _charaDataManager.RevertChara(handled);
                    }
                    UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.GposeActors.RevertTooltip"), CharaName(actor.Name.TextValue)));
                    ImGui.SetCursorPosX(pos);
                    DrawPoseData(handled?.MetaInfo, actor.Name.TextValue, true);
                }
            });

            ImGuiHelpers.ScaledDummy(2);
        }
    }

    private void BeginMcdfShare(string sourceId, bool isLocal, string name,
        McdfShareEntryDto? entry = null)
    {
        ResetMcdfShare();
        _mcdfShareOpen = true;
        _mcdfShareSourceId = sourceId;
        _mcdfShareSourceIsLocal = isLocal;
        _mcdfShareTargetName = name;
        _mcdfShareDescription = name;
        if (entry == null) return;
        _mcdfShareAllowedIndividuals.AddRange(entry.AllowedIndividuals);
        _mcdfShareAllowedSyncshells.AddRange(entry.AllowedSyncshells);
        _mcdfShareAllowDownload = McdfDownloadPolicy.IsAllowedByDefault(entry);
        _mcdfShareExpireDays = entry.ExpiresAtUtc is { } expiresAtUtc
            ? Math.Max(1, (int)Math.Ceiling((expiresAtUtc - DateTime.UtcNow).TotalDays))
            : 0;
    }

    private void ResetMcdfShare()
    {
        _mcdfShareDescription = string.Empty;
        _mcdfShareTargetName = string.Empty;
        _mcdfShareAllowedIndividuals.Clear();
        _mcdfShareAllowedSyncshells.Clear();
        _mcdfShareIndividualInput = string.Empty;
        _mcdfShareIndividualDropdownSelection = string.Empty;
        _mcdfShareSyncshellInput = string.Empty;
        _mcdfShareSyncshellDropdownSelection = string.Empty;
        _mcdfShareExpireDays = 0;
        _mcdfShareSourceId = string.Empty;
        _mcdfShareSourceIsLocal = false;
        _mcdfShareAllowDownload = false;
    }

    // Ouvert depuis la ligne d'une entrée : la source est déjà connue, il ne reste qu'à dire à qui.
    private void DrawMcdfShareForm()
    {
        if (string.IsNullOrEmpty(_mcdfShareSourceId)) return;

        UiSharedService.BeginSectionCard(
            string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Share.TitleFor"), _mcdfShareTargetName),
            FontAwesomeIcon.ShareAlt);

        if (_mcdfShareSourceIsLocal)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("CharaDataHub.Mcdf.Share.LocalWarning"), ImGuiColors.DalamudYellow);
        }

        ImGuiHelpers.ScaledDummy(3);
        SetLibraryFieldWidth();
        ImGui.InputTextWithHint("##mcdfShareDescription", Loc.Get("CharaDataHub.Mcd.Online.Table.Description"), ref _mcdfShareDescription, 128);
        if (_mcdfShareSourceIsLocal) DrawLibraryReplaceNotice(_mcdfShareDescription, _mcdfShareAllowedIndividuals.Count + _mcdfShareAllowedSyncshells.Count == 0);
        ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
        ImGui.InputInt(Loc.Get("CharaDataHub.Mcdf.Share.Expiration"), ref _mcdfShareExpireDays);

        float addWidth = CapsuleButton.MeasureWidth(Loc.Get("CharaDataHub.Mcdf.Share.Add"));
        float pickerWidth = MathF.Min(220f * ImGuiHelpers.GlobalScale,
            (ImGui.GetContentRegionAvail().X - addWidth - ImGui.GetStyle().ItemSpacing.X * 2f) / 2f);

        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.ColorText(Loc.Get("CharaDataHub.Mcdf.Share.PairLabel"), ImGuiColors.DalamudGrey);
        _uiSharedService.DrawHelpText(Loc.Get("CharaDataHub.Mcdf.Share.PairHelp"));
        DrawMcdfShareIndividualDropdown(pickerWidth);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(pickerWidth);
        if (ImGui.InputTextWithHint("##mcdfShareUidInput", Loc.Get("CharaDataHub.Mcdf.Share.PairPlaceholder"), ref _mcdfShareIndividualInput, 32))
        {
            _mcdfShareIndividualDropdownSelection = string.Empty;
        }
        ImGui.SameLine();
        var normalizedUid = NormalizeUidCandidate(_mcdfShareIndividualInput);
        using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedUid)
            || _mcdfShareAllowedIndividuals.Any(p => string.Equals(p, normalizedUid, StringComparison.OrdinalIgnoreCase))))
        {
            if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##mcdfShareUid"))
            {
                _mcdfShareAllowedIndividuals.Add(normalizedUid);
                _mcdfShareIndividualInput = string.Empty;
                _mcdfShareIndividualDropdownSelection = string.Empty;
            }
        }

        foreach (var uid in _mcdfShareAllowedIndividuals.ToArray())
        {
            using (ImRaii.PushId("mcdfShareUid" + uid))
            {
                ImGui.AlignTextToFramePadding();
                ImGui.BulletText(FormatPairLabel(uid));
                ImGui.SameLine();
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Remove")))
                {
                    _mcdfShareAllowedIndividuals.Remove(uid);
                }
            }
        }

        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.ColorText(Loc.Get("CharaDataHub.Mcdf.Share.SyncshellLabel"), ImGuiColors.DalamudGrey);
        _uiSharedService.DrawHelpText(Loc.Get("CharaDataHub.Mcdf.Share.SyncshellHelp"));
        DrawMcdfShareSyncshellDropdown(pickerWidth);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(pickerWidth);
        if (ImGui.InputTextWithHint("##mcdfShareSyncshellInput", Loc.Get("CharaDataHub.Mcdf.Share.SyncshellPlaceholder"), ref _mcdfShareSyncshellInput, 32))
        {
            _mcdfShareSyncshellDropdownSelection = string.Empty;
        }
        ImGui.SameLine();
        var normalizedSyncshell = NormalizeSyncshellCandidate(_mcdfShareSyncshellInput);
        using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedSyncshell)
            || _mcdfShareAllowedSyncshells.Any(p => string.Equals(p, normalizedSyncshell, StringComparison.OrdinalIgnoreCase))))
        {
            if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##mcdfShareShell"))
            {
                _mcdfShareAllowedSyncshells.Add(normalizedSyncshell);
                _mcdfShareSyncshellInput = string.Empty;
                _mcdfShareSyncshellDropdownSelection = string.Empty;
            }
        }

        foreach (var shell in _mcdfShareAllowedSyncshells.ToArray())
        {
            using (ImRaii.PushId("mcdfShareShell" + shell))
            {
                ImGui.AlignTextToFramePadding();
                ImGui.BulletText(FormatSyncshellLabel(shell));
                ImGui.SameLine();
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Remove")))
                {
                    _mcdfShareAllowedSyncshells.Remove(shell);
                }
            }
        }

        ImGuiHelpers.ScaledDummy(4f);
        string cancelLabel = Loc.Get("CharaDataHub.Mcdf.Share.Cancel");
        string shareLabel = Loc.Get("CharaDataHub.Mcdf.Share.Create");
        var current = !_mcdfShareSourceIsLocal && Guid.TryParse(_mcdfShareSourceId, out var currentId)
            ? _mcdfShareManager.OwnShares.FirstOrDefault(e => e.Id == currentId)
            : null;
        bool canUpload = true;
        if (_mcdfShareSourceIsLocal)
        {
            DrawMcdfEncryptionToggle();
            canUpload = DrawMcdfEncryptionWarning() && _mcdfShareManager.HasLoadedShares;
        }
        bool encrypted = _mcdfShareSourceIsLocal ? _mareConfigService.Current.EncryptMcdfShares : current is { Format: McdfShareFormats.EndToEnd };
        DrawMcdfDownloadToggle(encrypted, McdfDownloadPolicy.IsAllowedByDefault(current));
        ImGuiHelpers.ScaledDummy(4f);
        if (current != null && (current.AllowedIndividuals.Count > 0 || current.AllowedSyncshells.Count > 0))
        {
            using (ImRaii.Disabled(_mcdfShareManager.IsBusy))
            {
                if (CapsuleButton.Draw(Loc.Get("CharaDataHub.Mcdf.Share.RevokeAll"), role: CapsuleButtonRole.Destructive))
                {
                    _ = _mcdfShareManager.UpdateShareAsync(new UmbraSync.API.Dto.McdfShare.McdfShareUpdateRequestDto
                    {
                        ShareId = current.Id,
                        Description = current.Description,
                        AllowedIndividuals = [],
                        AllowedSyncshells = [],
                        ExpiresAtUtc = current.ExpiresAtUtc,
                    });
                    _mcdfShareOpen = false;
                    return;
                }
            }
            UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Mcdf.Share.RevokeAllTooltip"));
            CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(cancelLabel) + CapsuleButton.MeasureWidth(shareLabel, FontAwesomeIcon.ShareAlt) + ImGui.GetStyle().ItemSpacing.X);
        }

        bool canShare = canUpload && !_mcdfShareManager.IsBusy && (_mcdfShareAllowedIndividuals.Count > 0 || _mcdfShareAllowedSyncshells.Count > 0);
        if (DrawHubFormFooter(null, cancelLabel, shareLabel, FontAwesomeIcon.ShareAlt, canShare, null, out bool cancelled))
        {
            DateTime? expiresAt = _mcdfShareExpireDays <= 0 ? null : DateTime.UtcNow.AddDays(_mcdfShareExpireDays);
            if (_mcdfShareSourceIsLocal)
            {
                var description = _mcdfShareDescription;
                var filePath = _mcdfShareSourceId;
                var individuals = _mcdfShareAllowedIndividuals.ToList();
                var syncshells = _mcdfShareAllowedSyncshells.ToList();
                bool allowDownload = _mcdfShareAllowDownload;
                _ = RunLibraryTask(() => _mcdfShareManager.CreateShareFromFileAsync(description, filePath, individuals, syncshells, expiresAt, allowDownload, CancellationToken.None));
            }
            else
            {
                // Server share: update access lists on existing share
                var shareGuid = Guid.Parse(_mcdfShareSourceId);
                _ = _mcdfShareManager.UpdateShareAsync(new UmbraSync.API.Dto.McdfShare.McdfShareUpdateRequestDto
                {
                    ShareId = shareGuid,
                    Description = _mcdfShareDescription,
                    AllowedIndividuals = _mcdfShareAllowedIndividuals.ToList(),
                    AllowedSyncshells = _mcdfShareAllowedSyncshells.ToList(),
                    ExpiresAtUtc = expiresAt,
                    DownloadBlocked = encrypted ? !_mcdfShareAllowDownload : null,
                });
            }
            _mcdfShareOpen = false;
        }
        else if (cancelled)
        {
            _mcdfShareOpen = false;
        }
    }

    private void DrawMcdfShareIndividualDropdown(float width)
    {
        ImGui.SetNextItemWidth(width);
        var previewSource = string.IsNullOrEmpty(_mcdfShareIndividualDropdownSelection)
            ? _mcdfShareIndividualInput
            : _mcdfShareIndividualDropdownSelection;
        var previewLabel = string.IsNullOrEmpty(previewSource)
            ? Loc.Get("CharaDataHub.Mcdf.Share.PickPair")
            : FormatPairLabel(previewSource);

        using var combo = UiSharedService.Combo("##mcdfShareUidDropdown", previewLabel, ImGuiComboFlags.None);
        if (!combo)
        {
            return;
        }

        foreach (var pair in _pairManager.DirectPairs
            .OrderBy(p => p.GetNoteOrName() ?? p.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase))
        {
            var normalized = pair.UserData.UID;
            var display = FormatPairLabel(normalized);
            bool selected = string.Equals(normalized, _mcdfShareIndividualDropdownSelection, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(display, selected))
            {
                _mcdfShareIndividualDropdownSelection = normalized;
                _mcdfShareIndividualInput = normalized;
            }
        }
    }

    private void DrawMcdfShareSyncshellDropdown(float width)
    {
        ImGui.SetNextItemWidth(width);
        var previewSource = string.IsNullOrEmpty(_mcdfShareSyncshellDropdownSelection)
            ? _mcdfShareSyncshellInput
            : _mcdfShareSyncshellDropdownSelection;
        var previewLabel = string.IsNullOrEmpty(previewSource)
            ? Loc.Get("CharaDataHub.Mcdf.Share.PickSyncshell")
            : FormatSyncshellLabel(previewSource);

        using var combo = UiSharedService.Combo("##mcdfShareSyncshellDropdown", previewLabel, ImGuiComboFlags.None);
        if (!combo)
        {
            return;
        }

        foreach (var group in _pairManager.Groups.Values
            .OrderBy(g => _serverConfigurationManager.GetNoteForGid(g.GID) ?? g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase))
        {
            var gid = group.GID;
            var display = FormatSyncshellLabel(gid);
            bool selected = string.Equals(gid, _mcdfShareSyncshellDropdownSelection, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(display, selected))
            {
                _mcdfShareSyncshellDropdownSelection = gid;
                _mcdfShareSyncshellInput = gid;
            }
        }
    }

    private string NormalizeUidCandidate(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return string.Empty;
        }

        var trimmed = candidate.Trim();

        foreach (var pair in _pairManager.DirectPairs)
        {
            var alias = pair.UserData.Alias;
            var aliasOrUid = pair.UserData.AliasOrUID;
            var note = pair.GetNoteOrName();

            if (string.Equals(pair.UserData.UID, trimmed, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(alias) && string.Equals(alias, trimmed, StringComparison.OrdinalIgnoreCase))
                || string.Equals(aliasOrUid, trimmed, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(note) && string.Equals(note, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                return pair.UserData.UID;
            }
        }

        return trimmed;
    }

    private string NormalizeSyncshellCandidate(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return string.Empty;
        }

        var trimmed = candidate.Trim();

        foreach (var group in _pairManager.Groups.Values)
        {
            var alias = group.GroupAlias;
            var aliasOrGid = group.GroupAliasOrGID;
            var note = _serverConfigurationManager.GetNoteForGid(group.GID);

            if (string.Equals(group.GID, trimmed, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(alias) && string.Equals(alias, trimmed, StringComparison.OrdinalIgnoreCase))
                || string.Equals(aliasOrGid, trimmed, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(note) && string.Equals(note, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                return group.GID;
            }
        }

        return trimmed;
    }

    private string FormatUidWithName(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return string.Empty;
        var note = _serverConfigurationManager.GetNoteForUid(uid);
        if (!string.IsNullOrEmpty(note)) return note;
        var pair = _pairManager.DirectPairs.FirstOrDefault(p => string.Equals(p.UserData.UID, uid, StringComparison.OrdinalIgnoreCase));
        if (pair != null)
        {
            var alias = pair.UserData.Alias;
            if (!string.IsNullOrEmpty(alias)) return alias;
            return pair.UserData.AliasOrUID;
        }
        return uid;
    }

    private string FormatPairLabel(string candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return string.Empty;
        }

        foreach (var pair in _pairManager.DirectPairs)
        {
            var alias = pair.UserData.Alias;
            var aliasOrUid = pair.UserData.AliasOrUID;
            var note = pair.GetNoteOrName();

            if (string.Equals(pair.UserData.UID, candidate, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(alias) && string.Equals(alias, candidate, StringComparison.OrdinalIgnoreCase))
                || string.Equals(aliasOrUid, candidate, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(note) && string.Equals(note, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return string.IsNullOrEmpty(note) ? aliasOrUid : $"{note} ({aliasOrUid})";
            }
        }

        return candidate;
    }

    private string FormatSyncshellLabel(string candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return string.Empty;
        }

        foreach (var group in _pairManager.Groups.Values)
        {
            var alias = group.GroupAlias;
            var aliasOrGid = group.GroupAliasOrGID;
            var note = _serverConfigurationManager.GetNoteForGid(group.GID);

            if (string.Equals(group.GID, candidate, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(alias) && string.Equals(alias, candidate, StringComparison.OrdinalIgnoreCase))
                || string.Equals(aliasOrGid, candidate, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(note) && string.Equals(note, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return string.IsNullOrEmpty(note) ? aliasOrGid : $"{note} ({aliasOrGid})";
            }
        }

        return candidate;
    }


    private void DrawPoseData(CharaDataMetaInfoExtendedDto? metaInfo, string actor, bool hasValidGposeTarget)
    {
        if (metaInfo == null || !metaInfo.HasPoses) return;

        bool isInGpose = _uiSharedService.IsInGpose;
        var start = ImGui.GetCursorPosX();
        foreach (var item in metaInfo.PoseExtended)
        {
            if (!item.HasPoseData) continue;

            float DrawIcon(float s)
            {
                ImGui.SetCursorPosX(s);
                var posX = ImGui.GetCursorPosX();
                _uiSharedService.IconText(item.HasWorldData ? FontAwesomeIcon.Circle : FontAwesomeIcon.Running);
                if (item.HasWorldData)
                {
                    ImGui.SameLine();
                    ImGui.SetCursorPosX(posX);
                    using var col = ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.WindowBg));
                    _uiSharedService.IconText(FontAwesomeIcon.Running);
                    ImGui.SameLine();
                    ImGui.SetCursorPosX(posX);
                    _uiSharedService.IconText(FontAwesomeIcon.Running);
                }
                ImGui.SameLine();
                return ImGui.GetCursorPosX();
            }

            string tooltip = string.IsNullOrEmpty(item.Description) ? Loc.Get("CharaDataHub.Apply.Pose.NoDescription") : string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.Pose.Description"), item.Description);
            if (!isInGpose)
            {
                start = DrawIcon(start);
                UiSharedService.AttachToolTip(tooltip + UiSharedService.TooltipSeparator + (item.HasWorldData ? GetWorldDataTooltipText(item) + UiSharedService.TooltipSeparator + Loc.Get("CharaDataHub.Apply.Pose.ShowOnMap") : string.Empty));
                if (item.HasWorldData && ImGui.IsItemClicked(ImGuiMouseButton.Left))
                {
                    _dalamudUtilService.SetMarkerAndOpenMap(item.Position, item.Map);
                }
            }
            else
            {
                tooltip += UiSharedService.TooltipSeparator + string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.Pose.ApplyToTarget"), CharaName(actor));
                if (item.HasWorldData) tooltip += Environment.NewLine + string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Apply.Pose.ApplyWorldPos"), CharaName(actor))
                        + UiSharedService.TooltipSeparator + Loc.Get("CharaDataHub.Apply.Pose.WorldPosCaution");
                start = GposePoseAction(currentStart =>
                {
                    var newStart = DrawIcon(currentStart);
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
                    {
                        _ = _charaDataManager.ApplyPoseData(item, actor);
                    }
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && UiSharedService.CtrlPressed())
                    {
                        _ = _charaDataManager.ApplyWorldDataToTarget(item, actor);
                    }

                    return newStart;
                }, tooltip, hasValidGposeTarget, start);
                ImGui.SameLine();
            }
        }
        if (metaInfo.PoseExtended.Any()) ImGui.NewLine();
    }



    // Le navigateur de profils vit désormais dans Social ; la page garde son état (recherche, cartes) ici.
    public void DrawProfilesPage()
    {
        using var id = ImRaii.PushId("profilesPage");
        DrawProfileBrowser(UiSharedService.AccentColor);
    }

    private void DrawProfileBrowser(Vector4 accent)
    {
        _umbraProfileManager.RequestOwnCharacterProfiles();
        var cachedProfiles = _umbraProfileManager.GetCachedProfiles();

        var currentUid = _umbraProfileManager.CurrentUid;
        var searchTerms = _profileBrowserSearch.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var filtered = cachedProfiles.Where(p =>
            (currentUid == null || !string.Equals(p.Key.User.UID, currentUid, StringComparison.Ordinal)) && IsListed(p.Key, p.Profile)).ToList();
        var own = _umbraProfileManager.GetOwnCharacterProfiles().Where(p => IsListed(p.Key, p.Profile)).ToList();

        bool IsListed((API.Data.UserData User, string? CharName, uint? WorldId) key, UmbraProfileData profile)
        {
            if (string.IsNullOrWhiteSpace(profile.RpFirstName) && string.IsNullOrWhiteSpace(profile.RpLastName))
                return false;
            if (searchTerms.Length == 0) return true;

            var note = _serverConfigurationManager.GetNoteForUid(key.User.UID);
            var journalSubject = _rpJournal?.TryGetSubject(key.CharName, key.WorldId ?? 0);
            foreach (var term in searchTerms)
            {
                if (journalSubject != null && RpJournalQuery.Matches(journalSubject, [term])) continue;
                if (!(Matches(key.User.AliasOrUID, term) || Matches(key.CharName, term) || Matches(note, term)
                      || Matches(profile.RpFirstName, term) || Matches(profile.RpLastName, term) || Matches(profile.RpTitle, term)
                      || Matches(profile.RpOccupation, term) || Matches(profile.RpAffiliation, term) || Matches(profile.RpResidence, term)
                      || Matches(profile.RpRace, term) || Matches(profile.RpEthnicity, term) || Matches(profile.RpAlignment, term)
                      || Matches(profile.RpDescription, term) || Matches(profile.RpAdditionalInfo, term) || Matches(profile.Description, term)))
                    return false;
            }

            return true;

            static bool Matches(string? value, string term)
                => !string.IsNullOrEmpty(value)
                   && CultureInfo.InvariantCulture.CompareInfo.IndexOf(value, term, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
        }

        var clearLabel = Loc.Get("Settings.ProfileBrowser.ClearCache");
        var headerTop = ImGui.GetCursorPosY();
        var headerRight = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.SetCursorPosY(headerTop + (CapsuleButton.HitRegionHeight - ImGui.GetTextLineHeight()) / 2f);
        ImGui.TextColored(ImGuiColors.DalamudGrey,
            string.Format(CultureInfo.InvariantCulture, Loc.Get(filtered.Count == 1 ? "Settings.ProfileBrowser.CachedProfile" : "Settings.ProfileBrowser.CachedProfiles"), filtered.Count));
        ImGui.SameLine();
        ImGui.SetCursorPos(new Vector2(headerRight - CapsuleButton.MeasureWidth(clearLabel, FontAwesomeIcon.Trash), headerTop));
        if (CapsuleButton.Draw(clearLabel, FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive))
        {
            _clearProfileCacheConfirmShown = true;
            ImGui.OpenPopup("###profileCacheClearPopup");
        }

        if (ImGui.BeginPopupModal(Loc.Get("Settings.ProfileBrowser.ClearCache.ConfirmTitle") + "###profileCacheClearPopup", ref _clearProfileCacheConfirmShown, UiSharedService.PopupWindowFlags))
        {
            UiSharedService.TextWrapped(Loc.Get("Settings.ProfileBrowser.ClearCache.ConfirmMessage"));
            ImGui.Separator();
            ImGui.Spacing();
            var confirmButtonWidth = (ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X - ImGui.GetStyle().ItemSpacing.X) / 2f;

            if (ImGui.Button(Loc.Get("Common.Cancel") + "##cancelProfileCacheClear", new Vector2(confirmButtonWidth, 0)))
                _clearProfileCacheConfirmShown = false;
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.ThemeDestructive))
            {
                if (ImGui.Button(Loc.Get("Settings.ProfileBrowser.ClearCache.ConfirmYes"), new Vector2(confirmButtonWidth, 0)))
                {
                    _clearProfileCacheConfirmShown = false;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            _umbraProfileManager.ClearPersistedProfileCache();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to clear the profile cache");
                        }
                    });
                    _profileCardHeights.Clear();
                }
            }

            UiSharedService.SetScaledWindowSize(350);
            ImGui.EndPopup();
        }

        bool journalButton = _rpJournal is { HasOwner: true };
        var openJournalLabel = Loc.Get("CharaDataHub.Profiles.OpenJournal");
        float openJournalWidth = journalButton
            ? _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Feather, openJournalLabel) + ImGui.GetStyle().ItemSpacing.X
            : 0f;
        ImGui.SetNextItemWidth(MathF.Max(1f, ImGui.GetContentRegionAvail().X - openJournalWidth));
        ImGui.InputTextWithHint("##profileBrowserSearch", Loc.Get("Settings.ProfileBrowser.SearchHint"), ref _profileBrowserSearch, 100);
        if (journalButton)
        {
            ImGui.SameLine();
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Feather, openJournalLabel))
                Mediator.Publish(new OpenJournalMessage());
            UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Profiles.OpenJournal.Tooltip"));
        }

        ImGuiHelpers.ScaledDummy(2f);
        using (ImRaii.PushId("profilesTabs"))
        {
            string[] tabLabels = [Loc.Get("CharaDataHub.Profiles.Tab.All"), Loc.Get("CharaDataHub.Profiles.Tab.Mine"), Loc.Get("CharaDataHub.Profiles.Tab.Others")];
            FontAwesomeIcon[] tabIcons = [FontAwesomeIcon.LayerGroup, FontAwesomeIcon.User, FontAwesomeIcon.Users];
            DrawSubTabButtons(tabLabels, tabIcons, ref _profilesSubTab, accent);
        }
        ImGuiHelpers.ScaledDummy(4f);

        bool showOwn = _profilesSubTab != ProfilesTabOthers;
        bool showOthers = _profilesSubTab != ProfilesTabMine;
        if (!showOwn) own = [];
        if (!showOthers) filtered = [];

        if (filtered.Count == 0 && own.Count == 0)
        {
            ImGuiHelpers.ScaledDummy(10f);
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("Settings.ProfileBrowser.NoResults"));
            return;
        }

        if (!ImGui.BeginChild("##profileBrowserScroll", ImGui.GetContentRegionAvail(), false))
            return;

        var cardSpacing = 6f * ImGuiHelpers.GlobalScale;
        if (own.Count > 0)
        {
            DrawOwnProfileGroup(Loc.Get("Settings.ProfileBrowser.MyCharacter"), own.Where(p => IsCurrentCharacter(p.Key)).ToList(), accent, cardSpacing, deletable: false);
            DrawOwnProfileGroup(Loc.Get("Settings.ProfileBrowser.OwnCharacters"), own.Where(p => !IsCurrentCharacter(p.Key)).ToList(), accent, cardSpacing, deletable: true);
            if (filtered.Count > 0)
            {
                ImGuiHelpers.ScaledDummy(4f);
                UiSharedService.ColorText(Loc.Get("Settings.ProfileBrowser.OtherProfiles"), accent);
                ImGuiHelpers.ScaledDummy(2f);
            }
        }

        var clipMin = ImGui.GetWindowPos().Y;
        var clipMax = clipMin + ImGui.GetWindowHeight();
        float defaultHeight = _profileCardHeights.Count > 0 ? _profileCardHeights.Values.Average() : 90f * ImGuiHelpers.GlobalScale;
        foreach (var entry in filtered)
        {
            var heightKey = $"{entry.Key.User.UID}_{entry.Key.CharName}_{entry.Key.WorldId}";
            var height = _profileCardHeights.TryGetValue(heightKey, out var knownHeight) ? knownHeight : defaultHeight;
            var top = ImGui.GetCursorScreenPos().Y;
            if (top + height < clipMin || top > clipMax)
            {
                ImGui.Dummy(new Vector2(1f, height + cardSpacing));
                continue;
            }

            var startY = ImGui.GetCursorPosY();
            DrawProfileCard(entry.Key, entry.Profile, accent);
            _profileCardHeights[heightKey] = ImGui.GetCursorPosY() - startY;
            ImGui.Dummy(new Vector2(1f, cardSpacing));
        }

        ImGui.EndChild();
    }

    private void DrawProfileCard(
        (API.Data.UserData User, string? CharName, uint? WorldId) key,
        UmbraProfileData profile, Vector4 accent, bool deletable = false)
    {
        var portraitSize = 64f * ImGuiHelpers.GlobalScale;

        // Resolve display data
        var firstName = profile.RpFirstName ?? string.Empty;
        var lastName = profile.RpLastName ?? string.Empty;
        var rpName = $"{firstName} {lastName}".Trim();
        var charName = key.CharName ?? "?";
        var worldId = key.WorldId ?? 0;
        var worldName = worldId > 0 && _dalamudUtilService.WorldData.Value.TryGetValue((ushort)worldId, out var wn) ? wn : string.Empty;
        var uid = key.User.AliasOrUID;
        var note = (_rpJournal == null ? _serverConfigurationManager.GetNoteForCharacter(key.User.UID, key.CharName, key.WorldId) : null)
                   ?? _serverConfigurationManager.GetNoteForUid(key.User.UID);
        var journalSubject = deletable || string.Equals(key.User.UID, _umbraProfileManager.CurrentUid, StringComparison.Ordinal)
            ? null : _rpJournal?.TryGetSubject(key.CharName, key.WorldId ?? 0);

        var cardStyle = profile.CardStyle.Value;
        using var cardAccentScope = UiSharedService.PushProfileAccent(cardStyle.AccentColor);
        using var cardThemeColors = UiSharedService.PushThemeContentColors();
        var sheetPalette = ProfileSheetBackground.PaletteOf(cardStyle);
        var cardAccent = sheetPalette?.Accent
            ?? ProfileSheetBackground.CustomColor(cardStyle.SheetTitleColor)
            ?? ProfileSheetBackground.CustomColor(cardStyle.AccentColor);

        // Name color
        var nameColor = !string.IsNullOrEmpty(profile.RpNameColor)
            ? UiSharedService.HexToVector4(profile.RpNameColor)
            : cardAccent ?? accent;
        var honorific = ResolveCardHonorific(key);
        var title = honorific?.Title ?? profile.RpTitle ?? string.Empty;
        var titleColor = honorific?.Color
            ?? ProfileSheetBackground.CustomColor(cardStyle.TextColor)
            ?? sheetPalette?.Value
            ?? ProfileSheetBackground.CustomColor(cardStyle.SheetTextColor)
            ?? nameColor;

        // Texture cache key
        var texKey = $"{key.User.UID}_{key.CharName}_{key.WorldId}";
        var profileTexture = _uiSharedService.ProfileTextures.GetTexture(profile.RpImageData);
        var bannerTexture = _uiSharedService.ProfileTextures.GetTexture(profile.RpBannerData);

        var openButtonHovered = false;
        UiSharedService.DrawCard($"profileCard_{texKey}", () =>
        {
            var dl = ImGui.GetWindowDrawList();

            // Portrait (left side)
            var rowTop = ImGui.GetCursorPosY();
            var portraitStart = ImGui.GetCursorScreenPos();
            var portraitRounding = 10f * ImGuiHelpers.GlobalScale;
            if (profileTexture != null && profileTexture.Handle != IntPtr.Zero)
            {
                bool tallerThanWide = profileTexture.Height >= profileTexture.Width;
                var stretchFactor = tallerThanWide ? portraitSize / profileTexture.Height : portraitSize / profileTexture.Width;
                var newW = profileTexture.Width * stretchFactor;
                var newH = profileTexture.Height * stretchFactor;
                var offX = (portraitSize - newW) / 2f;
                var offY = (portraitSize - newH) / 2f;

                var pMin = new Vector2(portraitStart.X + offX, portraitStart.Y + offY);
                var pMax = new Vector2(pMin.X + newW, pMin.Y + newH);
                dl.AddImageRounded(profileTexture.Handle, pMin, pMax,
                    Vector2.Zero, Vector2.One, ImGui.GetColorU32(new Vector4(1, 1, 1, 1)), portraitRounding);
            }
            else
            {
                var pEnd = new Vector2(portraitStart.X + portraitSize, portraitStart.Y + portraitSize);
                dl.AddRectFilled(portraitStart, pEnd, ImGui.GetColorU32(nameColor with { W = 0.16f }), portraitRounding);
                var initials = UiSharedService.GetInitials(!string.IsNullOrEmpty(rpName) ? rpName : charName);
                if (initials.Length > 0)
                {
                    using var initialsFont = _uiSharedService.UidFont.Push();
                    var textSize = ImGui.CalcTextSize(initials);
                    dl.AddText(new Vector2(portraitStart.X + (portraitSize - textSize.X) / 2f, portraitStart.Y + (portraitSize - textSize.Y) / 2f),
                        ImGui.GetColorU32(nameColor with { W = 0.85f }), initials);
                }
            }
            dl.AddRect(portraitStart, new Vector2(portraitStart.X + portraitSize, portraitStart.Y + portraitSize),
                ImGui.GetColorU32(nameColor with { W = 0.45f }), portraitRounding, ImDrawFlags.None, ImGuiHelpers.GlobalScale);

            ImGui.Dummy(new Vector2(portraitSize, portraitSize));
            ImGui.SameLine();

            // Right side: info. On réserve la place du bouton pour que les noms longs passent à la ligne
            // au lieu de passer dessous.
            var openLabel = Loc.Get("Settings.ProfileBrowser.LearnMore");
            var pair = GetOpenablePair(key.User.UID);
            var hasOpenButton = pair != null;
            var buttonReserve = hasOpenButton
                ? CapsuleButton.MeasureWidth(openLabel) + ImGui.GetStyle().ItemSpacing.X * 4
                : 0f;
            var textWidth = MathF.Max(80f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - buttonReserve);
            var displayName = !string.IsNullOrEmpty(rpName) ? rpName : charName;
            ImGui.BeginGroup();
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + textWidth);

            if (string.IsNullOrEmpty(title))
            {
                float nameHeight;
                using (_uiSharedService.UidFont.Push())
                    nameHeight = ImGui.CalcTextSize(displayName, false, textWidth).Y;
                var topSpace = (portraitSize - nameHeight) / 2f - ImGui.GetStyle().ItemSpacing.Y;
                if (topSpace > 0f)
                    ImGui.Dummy(new Vector2(1f, topSpace));
            }

            // RP Name (colored)
            using (_uiSharedService.UidFont.Push())
                UiSharedService.ColorText(displayName, nameColor);

            // Title (if any)
            if (!string.IsNullOrEmpty(title))
            {
                using var _ = _uiSharedService.GameFont.Push();
                UiSharedService.ColorText(title, titleColor);
            }

            if (journalSubject != null)
            {
                JournalTrustStyle.DrawDot(journalSubject.Trust);
                ImGui.SameLine(0, 6f * ImGuiHelpers.GlobalScale);
                var journalLine = JournalTrustStyle.Label(journalSubject.Trust);
                if (!string.IsNullOrWhiteSpace(journalSubject.Relation)) journalLine += " · " + journalSubject.Relation;
                UiSharedService.ColorText(journalLine, ImGuiColors.DalamudGrey);
                UiSharedService.AttachToolTip(Loc.Get("Journal.Card.InJournal"));
            }

            ImGui.PopTextWrapPos();
            ImGui.EndGroup();

            // Bouton calé à droite, centré sur la hauteur de la rangée (portrait ou texte, le plus haut des deux).
            if (pair != null)
            {
                var rowHeight = ImGui.GetCursorPosY() - ImGui.GetStyle().ItemSpacing.Y - rowTop;
                var deleteLabel = Loc.Get("Settings.ProfileBrowser.DeleteCharacter");
                float buttonsWidth = CapsuleButton.MeasureWidth(openLabel)
                    + (deletable ? CapsuleButton.MeasureWidth(deleteLabel, FontAwesomeIcon.Trash) + ImGui.GetStyle().ItemSpacing.X : 0f);
                float buttonY = rowTop + MathF.Max(0f, (rowHeight - CapsuleButton.HitRegionHeight) / 2f);
                ImGui.SetCursorPos(new Vector2(
                    ImGui.GetContentRegionAvail().X - buttonsWidth - ImGui.GetStyle().ItemSpacing.X * 3 + ImGui.GetCursorPosX(),
                    buttonY));
                if (deletable)
                {
                    using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
                    {
                        if (CapsuleButton.Draw(deleteLabel, FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive))
                            _ = DeleteOwnCharacterProfileAsync(key);
                    }
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    {
                        openButtonHovered = true;
                        UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.ProfileBrowser.DeleteCharacter.Tooltip"), key.CharName ?? "?"));
                    }
                    ImGui.SameLine();
                    ImGui.SetCursorPosY(buttonY);
                }
                if (CapsuleButton.Draw(openLabel))
                {
                    Mediator.Publish(new ProfileOpenStandaloneMessage(pair, key.CharName, key.WorldId));
                }
                openButtonHovered |= ImGui.IsItemHovered();
            }
        }, stretchWidth: true, background: sheetPalette?.Veil,
            border: cardAccent is { } cardBorder ? cardBorder with { W = ProfileSheetBackground.BorderOpacity } : null,
            backgroundOverlay: bannerTexture is { } banner
                ? (min, max, rounding, background) => ProfileBanner.Draw(ImGui.GetWindowDrawList(), banner, min, max, background, rounding, cardStyle)
                : null);

        var identity = charName;
        if (!string.IsNullOrEmpty(worldName))
            identity += $" @ {worldName}";
        if (!string.Equals(key.User.UID, _apiController.UID, StringComparison.Ordinal))
            identity += $"  [{uid}]";
        if (!string.IsNullOrEmpty(note))
            identity += UiSharedService.TooltipSeparator + note;
        if (!openButtonHovered)
            UiSharedService.AttachToolTip(identity);
    }

    private (string Title, Vector4 Color)? ResolveCardHonorific((API.Data.UserData User, string? CharName, uint? WorldId) key)
    {
        string? base64;
        if (string.Equals(key.User.UID, _apiController.UID, StringComparison.Ordinal))
        {
            if (IsCurrentCharacter(key))
            {
                RefreshOwnHonorific();
                base64 = _ownHonorificBase64;
            }
            else
            {
                base64 = _umbraProfileManager.GetOwnHonorificBackup(key.CharName, key.WorldId);
            }
        }
        else
        {
            var pair = _pairManager.GetPairByUID(key.User.UID);
            base64 = pair is { IsVisible: true, LastReceivedCharacterData: { } live }
                     && string.Equals(pair.PlayerName, key.CharName, StringComparison.Ordinal) && pair.WorldId == key.WorldId
                ? live.HonorificData
                : _umbraProfileManager.GetKnownLastSeenHonorific(key.User, key.CharName, key.WorldId);
        }

        if (string.IsNullOrEmpty(base64)) return null;
        if (_parsedHonorifics.TryGetValue(base64, out var parsed)) return parsed;

        if (_parsedHonorifics.Count >= MaxParsedHonorifics) _parsedHonorifics.Clear();
        parsed = UiSharedService.ParseHonorific(base64);
        _parsedHonorifics[base64] = parsed;
        return parsed;
    }

    private void RefreshOwnHonorific()
    {
        var now = DateTime.UtcNow;
        if (now < _nextOwnHonorificRefresh) return;
        _nextOwnHonorificRefresh = now + OwnHonorificRefreshInterval;
        _ = RefreshOwnHonorificAsync();
    }

    private async Task RefreshOwnHonorificAsync()
    {
        try
        {
            _ownHonorificBase64 = await _uiSharedService.GetLocalHonorificAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lecture du titre Honorific local impossible");
        }
    }

    private void DrawOwnProfileGroup(string header,
        List<((API.Data.UserData User, string? CharName, uint? WorldId) Key, UmbraProfileData Profile)> entries,
        Vector4 accent, float cardSpacing, bool deletable)
    {
        if (entries.Count == 0) return;
        UiSharedService.ColorText(header, accent);
        ImGuiHelpers.ScaledDummy(2f);
        foreach (var entry in entries)
        {
            using var id = ImRaii.PushId($"{entry.Key.CharName}_{entry.Key.WorldId}");
            DrawProfileCard(entry.Key, entry.Profile, accent, deletable);
            ImGui.Dummy(new Vector2(1f, cardSpacing));
        }
        ImGuiHelpers.ScaledDummy(2f);
    }

    private async Task DeleteOwnCharacterProfileAsync((API.Data.UserData User, string? CharName, uint? WorldId) key)
    {
        if (string.IsNullOrEmpty(key.CharName) || key.WorldId is not > 0) return;
        try
        {
            var user = new API.Data.UserData(_apiController.UID);
            await _apiController.UserDeleteRpProfile(new API.Dto.User.UserDto(user) { CharacterName = key.CharName, WorldId = key.WorldId }).ConfigureAwait(false);
            _umbraProfileManager.ForgetOwnProfile(key.CharName, key.WorldId.Value);
            _profileCardHeights.Remove($"{key.User.UID}_{key.CharName}_{key.WorldId}");
            Mediator.Publish(new ClearProfileDataMessage(user, key.CharName, key.WorldId.Value));
            Mediator.Publish(new NotificationMessage(Loc.Get("EditProfile.DeleteRp.SuccessTitle"), Loc.Get("EditProfile.DeleteRp.SuccessBody"), NotificationType.Success));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Suppression de la fiche d'un autre personnage en échec");
            Mediator.Publish(new NotificationMessage(Loc.Get("EditProfile.DeleteRp.ErrorTitle"), Loc.Get("EditProfile.DeleteRp.ErrorBody"), NotificationType.Error));
        }
    }


    private Pair? GetOpenablePair(string uid)
    {
        var pair = _pairManager.GetPairByUID(uid);
        if (pair != null || !string.Equals(uid, _apiController.UID, StringComparison.Ordinal)) return pair;

        if (_selfPair == null || !string.Equals(_selfPair.UserData.UID, uid, StringComparison.Ordinal))
        {
            _selfPair?.Dispose();
            _selfPair = _pairFactory.Create(new API.Data.UserData(_apiController.UID, _apiController.DisplayName));
        }
        return _selfPair;
    }

    private bool IsCurrentCharacter((API.Data.UserData User, string? CharName, uint? WorldId) key)
    {
        if (!string.Equals(key.User.UID, _apiController.UID, StringComparison.Ordinal)) return false;
        var (charName, worldId) = _umbraProfileManager.ResolveCharacter(key.User);
        return string.Equals(key.CharName, charName, StringComparison.Ordinal) && key.WorldId == worldId;
    }

    internal static void DrawSubTabButtons(string[] subLabels, FontAwesomeIcon[] subIcons, ref int activeSubTab, System.Numerics.Vector4 accent, float reservedWidth = 0f)
    {
        const float btnH = 26f;
        const float btnSpacing = 5f;
        const float rounding = 4f;
        const float iconTextGap = 5f;
        const float btnPadX = 12f;

        var dl = ImGui.GetWindowDrawList();
        var availWidth = MathF.Max(0f, ImGui.GetContentRegionAvail().X - reservedWidth);

        var iconStrs = new string[subLabels.Length];
        var iconSzs = new System.Numerics.Vector2[subLabels.Length];
        var labelSzs = new System.Numerics.Vector2[subLabels.Length];
        var naturalW = new float[subLabels.Length];
        float totalW = btnSpacing * (subLabels.Length - 1);

        for (int i = 0; i < subLabels.Length; i++)
        {
            ImGui.PushFont(UiBuilder.IconFont);
            iconStrs[i] = subIcons[i].ToIconString();
            iconSzs[i] = ImGui.CalcTextSize(iconStrs[i]);
            ImGui.PopFont();
            labelSzs[i] = ImGui.CalcTextSize(subLabels[i]);
            naturalW[i] = iconSzs[i].X + iconTextGap + labelSzs[i].X + btnPadX;
            totalW += naturalW[i];
        }

        bool iconOnly = totalW > availWidth;

        var borderColor = UiSharedService.ThemeButtonActive;
        var bgColor = UiSharedService.WithAlpha(UiSharedService.ThemeWindowBg, 0.9f);
        var hoverBg = UiSharedService.ThemeButtonBg;

        for (int i = 0; i < subLabels.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0, btnSpacing);

            float w = iconOnly ? (availWidth - btnSpacing * (subLabels.Length - 1)) / subLabels.Length : naturalW[i];
            var p = ImGui.GetCursorScreenPos();
            ImGui.InvisibleButton($"##subTab_{i}", new System.Numerics.Vector2(w, btnH));
            bool hovered = ImGui.IsItemHovered();
            bool clicked = ImGui.IsItemClicked();
            bool isActive = activeSubTab == i;

            Vector4 bg;
            if (isActive) bg = accent;
            else if (hovered) bg = hoverBg;
            else bg = bgColor;
            dl.AddRectFilled(p, p + new System.Numerics.Vector2(w, btnH), ImGui.GetColorU32(bg), rounding);
            if (!isActive)
                dl.AddRect(p, p + new System.Numerics.Vector2(w, btnH), ImGui.GetColorU32(borderColor with { W = hovered ? 0.9f : 0.5f }), rounding);

            Vector4 textColor;
            if (isActive) textColor = UiSharedService.ThemeNavTextActive;
            else if (hovered) textColor = UiSharedService.ThemeNavTextHovered;
            else textColor = UiSharedService.ThemeNavText;
            var textColorU32 = ImGui.GetColorU32(textColor);

            if (iconOnly)
            {
                var ix = p.X + (w - iconSzs[i].X) / 2f;
                ImGui.PushFont(UiBuilder.IconFont);
                dl.AddText(new System.Numerics.Vector2(ix, p.Y + (btnH - iconSzs[i].Y) / 2f), textColorU32, iconStrs[i]);
                ImGui.PopFont();
                if (hovered) UiSharedService.AttachToolTip(subLabels[i]);
            }
            else
            {
                var contentW = iconSzs[i].X + iconTextGap + labelSzs[i].X;
                var startX = p.X + (w - contentW) / 2f;
                ImGui.PushFont(UiBuilder.IconFont);
                dl.AddText(new System.Numerics.Vector2(startX, p.Y + (btnH - iconSzs[i].Y) / 2f), textColorU32, iconStrs[i]);
                ImGui.PopFont();
                dl.AddText(new System.Numerics.Vector2(startX + iconSzs[i].X + iconTextGap, p.Y + (btnH - labelSzs[i].Y) / 2f), textColorU32, subLabels[i]);
            }

            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (clicked) activeSubTab = i;
        }
    }

    private void DrawHelpFoldout(string text)
    {
        if (_configService.Current.ShowHelpTexts)
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DrawTree(Loc.Get("CharaDataHub.HelpFoldout"), () =>
            {
                UiSharedService.TextWrapped(text);
            });
        }
    }

    private void DisableDisabled(Action drawAction)
    {
        if (_disableUI) ImGui.EndDisabled();
        drawAction();
        if (_disableUI) ImGui.BeginDisabled();
    }

    private CancellationTokenSource EnsureFreshCts(ref CancellationTokenSource? cts)
    {
        CancelAndDispose(ref cts);
        cts = new CancellationTokenSource();
        return cts;
    }

    private void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogTrace(ex, "Attempted to cancel CharaDataHubUi token after disposal");
        }

        cts.Dispose();
        cts = null;
    }
}