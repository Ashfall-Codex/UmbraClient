using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.API.Dto.HousingShare;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private const long PlaceSnapshotLifetimeMs = 250;
    private const long PlaceRetryDelayMs = 15_000;
    private const float PlaceEmptyPadding = 24f;
    private const int PlaceActiveSwitch = -1;
    private const int PlaceTitleSwitch = -2;
    private const int PlaceNameBufferSize = PlaceManager.MaxNameLength * 4;

    private enum PlaceView
    {
        List,
        Detail,
        Furniture,
        Npc,
        NpcElsewhere,
        Decor,
        Audience,
        CoEditing,
        Title,
        SharedWithMe,
        StagehandOptions,
        ArrivalOptions,
        Visit,
    }

    private sealed class PlaceNavigation
    {
        public PlaceView View { get; set; } = PlaceView.List;
        public PlaceView OptionsOrigin { get; set; } = PlaceView.List;
        public Guid PlaceId { get; set; }
        public string VisitKey { get; set; } = string.Empty;
        public bool CreateOpen { get; set; }
        public string CreateName { get; set; } = string.Empty;
        public Task<PlaceEntryDto?>? CreateTask { get; set; }
    }

    private sealed record PlaceSnapshot(IReadOnlyList<HousingShareEntryDto> Furniture, IReadOnlyList<HousingNpcScenario> Scenes,
        IReadOnlyList<HousingScenarioEntryDto> Scenarios, IReadOnlyList<StageShareEntryDto> Decors, int DecorNpcCount, int StrayCount, long TakenAt)
    {
        public static readonly PlaceSnapshot Empty = new([], [], [], [], 0, 0, 0);
    }

    private readonly PlaceManager? _placeManager;
    private readonly HousingLoads? _housingLoads;
    private readonly VisitShareSource? _visitShares;
    private readonly ArrivalOfferService? _arrivalOffers;
    private readonly VisitDisplays? _visitDisplays;
    private readonly PlaceTitleService? _placeTitles;
    private readonly PlaceNavigation _indoorNavigation = new();
    private readonly PlaceNavigation _outdoorNavigation = new();
    private readonly Dictionary<Guid, PlaceSnapshot> _placeSnapshots = [];
    private readonly Dictionary<(Guid PlaceId, int Element), bool> _placeSwitches = [];
    private PolledUiValue<StageLocationDto?>? _stageLocationPoll;
    private bool _placesInitialized;
    private long _placesRequestedAt;
    private string _placeConfirm = string.Empty;
    private Guid _placeRenamingId;
    private string _placeRenameText = string.Empty;
    private bool _placeRenameFocus;
    private HubSuccess? _placeSuccess;
    private readonly HubSuccess?[] _placeSuccessSeen = new HubSuccess?[4];
    private int _placeSuccessFrame;

    private async Task OpenPlacesHubAsync()
    {
        try
        {
            var location = await _dalamudUtilService.GetMapDataAsync().ConfigureAwait(false);
            _hubPage = location.HouseId != 0 ? HubPage.Indoor : HubPage.Outdoor;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lieu actuel illisible à l'ouverture du hub");
            _hubPage = HubPage.Indoor;
        }
        IsOpen = true;
    }

    private void OpenArrivalHub(OpenArrivalHubMessage message)
    {
        if (message.Catalog)
        {
            _hubPage = HubPage.DecorCatalog;
            _decorSubTab = DecorTabHere;
            _decorSearch = string.Empty;
            _decorPage = 0;
            _decorInitialized = false;
        }
        else
        {
            _hubPage = message.Outdoor ? HubPage.Outdoor : HubPage.Indoor;
            (message.Outdoor ? _outdoorNavigation : _indoorNavigation).View = PlaceView.List;
        }
        IsOpen = true;
        BringToFront();
    }

    private void DrawPlacesPage(PlaceKind kind)
    {
        var places = _placeManager;
        if (places == null || _housingShareManager_housing == null || _housingScenarioManager == null || _stageShareManager == null) return;

        if (!_uiSharedService.ApiController.IsConnected)
        {
            _placesInitialized = false;
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Unlink,
                Loc.Get("EmptyState.ServerRequired.Title"), Loc.Get("EmptyState.ServerRequired.Hint"));
            return;
        }

        bool retry = places is { IsLoaded: false, IsSupported: true } && Environment.TickCount64 - _placesRequestedAt > PlaceRetryDelayMs;
        if ((!_placesInitialized || retry) && !places.IsBusy)
        {
            _placesInitialized = true;
            RefreshPlaces(places);
        }

        UpdatePlacesBanner(places, kind);
        var navigation = kind == PlaceKind.Indoor ? _indoorNavigation : _outdoorNavigation;
        var here = CurrentPlaceKey(kind);
        if (navigation.View == PlaceView.Visit)
        {
            if (FindVisitPack(navigation, kind, here) is { } pack)
            {
                using (ImRaii.PushId(pack.Key)) DrawVisitPack(navigation, kind, pack);
                UiSharedService.EndSectionCard();
                DrawHubBanner();
                return;
            }
            GoToPlaceView(navigation, PlaceView.List);
        }

        if (!places.IsSupported && navigation.View is not (PlaceView.StagehandOptions or PlaceView.ArrivalOptions))
        {
            if (_uiSharedService.DrawEmptyState(PlaceIcon(kind), Loc.Get(kind == PlaceKind.Indoor ? "Places.Ui.Unsupported" : "Places.Ui.Unsupported.Outdoor"),
                    Loc.Get("Places.Ui.Unsupported.Hint"), Loc.Get("Places.Ui.Refresh"), FontAwesomeIcon.Sync, PlaceEmptyPadding * ImGuiHelpers.GlobalScale) && !places.IsBusy)
                RefreshPlacesPage(places);
            ImGuiHelpers.ScaledDummy(16f);
            DrawPlaceVisits(navigation, kind, here);
            ImGuiHelpers.ScaledDummy(8f);
            DrawPlaceOptionRows(navigation);
            DrawHubBanner();
            return;
        }

        if (!places.IsBusy) _placeSwitches.Clear();
        ConsumeCreatedPlace(navigation);

        bool general = navigation.View is PlaceView.List or PlaceView.SharedWithMe or PlaceView.StagehandOptions or PlaceView.ArrivalOptions;
        var place = general ? null : places.Find(navigation.PlaceId);
        if (place == null && !general) navigation.View = PlaceView.List;

        using (ImRaii.PushId(navigation.View.ToString()))
        {
            switch (navigation.View)
            {
                case PlaceView.List:
                    DrawPlaceList(places, navigation, kind, here);
                    break;
                case PlaceView.SharedWithMe:
                    DrawScenesSharedWithMe(navigation, kind);
                    break;
                case PlaceView.StagehandOptions:
                    DrawStagehandOptionsView(navigation);
                    break;
                case PlaceView.ArrivalOptions:
                    DrawArrivalOptionsView(navigation);
                    break;
                case PlaceView.Detail:
                    DrawPlaceDetail(places, navigation, place!, here);
                    break;
                case PlaceView.Furniture:
                    DrawPlaceFurniture(places, navigation, place!);
                    break;
                case PlaceView.Npc:
                    DrawPlaceNpcs(places, navigation, place!);
                    break;
                case PlaceView.NpcElsewhere:
                    DrawPlaceNpcElsewhere(places, navigation, place!);
                    break;
                case PlaceView.Decor:
                    DrawPlaceDecors(navigation, place!, here);
                    break;
                case PlaceView.Audience:
                    DrawPlaceAudience(places, navigation, place!);
                    break;
                case PlaceView.CoEditing:
                    DrawPlaceCoEditing(places, navigation, place!);
                    break;
                case PlaceView.Title:
                    DrawPlaceTitlePage(places, navigation, place!);
                    break;
            }
        }
        UiSharedService.EndSectionCard();
        DrawHubBanner();
    }

    private void RefreshPlaces(PlaceManager places)
    {
        _placesRequestedAt = Environment.TickCount64;
        _ = places.RefreshAsync(_closalCts?.Token ?? CancellationToken.None);
    }

    private void RefreshPlacesPage(PlaceManager places)
    {
        ClearPlaceErrors();
        RefreshPlaces(places);
        _ = _stageShareManager!.RefreshAvailableHereAsync();
    }

    private void ClearPlaceErrors()
    {
        _placeManager!.ClearError();
        _housingShareManager_housing!.ClearError();
        _housingScenarioManager!.ClearError();
        _stageShareManager!.ClearError();
    }

    private void UpdatePlacesBanner(PlaceManager places, PlaceKind kind)
    {
        var furniture = _housingShareManager_housing!;
        var scenarios = _housingScenarioManager!;
        var stages = _stageShareManager!;

        int frame = ImGui.GetFrameCount();
        bool resumed = frame - _placeSuccessFrame > 1;
        _placeSuccessFrame = frame;
        HubSuccess?[] current = [places.LastSuccess, furniture.LastSuccess, scenarios.LastSuccess, stages.LastSuccess];
        for (int i = 0; i < current.Length; i++)
        {
            if (ReferenceEquals(current[i], _placeSuccessSeen[i])) continue;
            _placeSuccessSeen[i] = current[i];
            if (!resumed && current[i] != null && (i == 0 || !places.IsBusy)) _placeSuccess = current[i];
        }

        string title = Loc.Get(kind == PlaceKind.Indoor ? "CharaDataHub.Nav.Indoor" : "CharaDataHub.Nav.Outdoor");
        string? status = null;
        float percent = 0f;
        if (furniture.IsBusy && furniture.ProgressStatus is { } furnitureStatus) (status, percent) = (furnitureStatus, furniture.ProgressPercent);
        else if (stages.IsBusy && stages.ProgressStatus is { } stageStatus) (status, percent) = (stageStatus, stages.ProgressPercent);
        else if (scenarios.IsBusy && scenarios.ProgressStatus is { } scenarioStatus) (status, percent) = (scenarioStatus, scenarios.ProgressPercent);
        else if (places.IsBusy || places.IsPublishing) status = Loc.Get("Places.Ui.Busy");
        UpdateHubBanner(PlaceIcon(kind), title, status, percent, _placeSuccess);
    }

    private static void DrawPlaceErrors(params string?[] errors)
    {
        string? error = Array.Find(errors, e => !string.IsNullOrEmpty(e));
        DrawHubPageStatus(null, error, null);
    }

    private void DrawDecorStatus(params string?[] others)
    {
        var decors = _stageShareManager!;
        DrawPlaceErrors(decors.PublishAnyway == null ? [.. others, decors.LastError] : others);
        if (decors.Confirmation is { } confirmation) DrawPublicationStatus(confirmation, decors.DismissConfirmation, decors.IsBusy, decors.ConfirmationMessage);
    }

    private static void DrawPublicationStatus(Func<Task>? publishAnyway, Action dismiss, bool busy, params string?[] errors)
    {
        string? message = Array.Find(errors, e => !string.IsNullOrEmpty(e));
        DrawHubPageStatus(null, publishAnyway == null ? message : null, null, publishAnyway == null ? null : message);
        DrawPublishAnyway(publishAnyway, dismiss, busy);
    }

    private static void DrawPublishAnyway(Func<Task>? publish, Action dismiss, bool busy)
    {
        if (publish == null || busy) return;

        using var pushId = ImRaii.PushId("publishAnyway");
        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        string label = Loc.Get("Places.Ui.Ground.PublishAnyway");
        if (CapsuleButton.DrawInline(Loc.Get("Common.Cancel"))) dismiss();
        CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(label));
        if (CapsuleButton.DrawInline(label, role: CapsuleButtonRole.Warning)) _ = publish();
        ImGuiHelpers.ScaledDummy(4f);
    }

    private PlaceKey? CurrentPlaceKey(PlaceKind kind)
    {
        PlaceKey? key;
        if (kind == PlaceKind.Indoor) key = PlaceKey.From(_housingLocationPoll.Poll(_logger));
        else if (CurrentStageLocation() is { } outdoor) key = PlaceKey.From(outdoor);
        else key = _dalamudUtilService.IsInDuty ? null : PlaceKey.From(_housingLocationPoll.Poll(_logger));
        return key is { } known && known.Kind == kind ? known : null;
    }

    private LocationInfo CurrentLocationFor(PlaceKind kind)
    {
        var location = _housingLocationPoll.Poll(_logger);
        return kind == PlaceKind.Outdoor ? PlaceKey.OutdoorArea(location) ?? location : location;
    }

    private static bool IsResidentialPlace(PlaceEntryDto place)
        => place.Kind == PlaceKind.Outdoor && PlaceKey.From(place) is { IsResidential: true };

    private static PlaceElement[] PlaceElementsOf(PlaceEntryDto place)
        => place.Kind == PlaceKind.Indoor || IsResidentialPlace(place)
            ? [PlaceElement.Furniture, PlaceElement.Npc, PlaceElement.Decor]
            : [PlaceElement.Npc, PlaceElement.Decor];

    private StageLocationDto? CurrentStageLocation()
    {
        var stages = _stageShareManager;
        if (stages is not { IsStagehandAvailable: true }) return null;
        _stageLocationPoll ??= new PolledUiValue<StageLocationDto?>(stages.GetLocationAsync, StageLocationPollInterval, null);
        return _stageLocationPoll.Poll(_logger);
    }

    private PlaceSnapshot SnapshotOf(PlaceManager places, PlaceEntryDto place)
    {
        long now = Environment.TickCount64;
        if (_placeSnapshots.TryGetValue(place.Id, out var known) && now - known.TakenAt < PlaceSnapshotLifetimeMs) return known;

        try
        {
            var strays = places.StraysFor(place);
            var decors = places.DecorsOf(place.Id);
            known = new PlaceSnapshot(places.FurnitureOf(place.Id), places.ScenesOf(place.Id), places.ScenariosOf(place.Id),
                decors, decors.Sum(CountDecorNpcs), strays.Furniture.Count + strays.Scenes.Count + strays.Decors.Count + strays.Scenarios.Count, now);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogTrace(ex, "Contenu d'un lieu modifié pendant sa lecture");
            known = (known ?? PlaceSnapshot.Empty) with { TakenAt = now };
        }
        _placeSnapshots[place.Id] = known;
        return known;
    }

    private static FontAwesomeIcon PlaceIcon(PlaceKind kind) => kind == PlaceKind.Indoor ? FontAwesomeIcon.Home : FontAwesomeIcon.Tree;

    private static string PlaceTitle(PlaceEntryDto place) => string.IsNullOrWhiteSpace(place.Name) ? Loc.Get("Places.Ui.Untitled") : PlaceTitleText.WithoutMark(place.Name);

    private static string DescribePlaceAddress(PlaceManager places, PlaceEntryDto place)
        => PlaceKey.From(place) is { } key ? places.DescribeKey(key) : Loc.Get("Places.Ui.UnknownAddress");

    private bool IsPlaceActive(PlaceEntryDto place)
        => _placeSwitches.TryGetValue((place.Id, PlaceActiveSwitch), out bool pending) ? pending : place.IsActive;

    private bool IsPlaceTitled(PlaceEntryDto place)
        => _placeSwitches.TryGetValue((place.Id, PlaceTitleSwitch), out bool pending) ? pending : PlaceTitleText.IsMarked(place.Name);

    private bool IsPlaceElementOn(PlaceEntryDto place, PlaceElement element)
        => _placeSwitches.TryGetValue((place.Id, (int)element), out bool pending) ? pending : PlaceManager.IsElementEnabled(place, element);

    private void SetPlaceActive(PlaceManager places, PlaceEntryDto place, bool active)
    {
        _placeSwitches[(place.Id, PlaceActiveSwitch)] = active;
        if (active && place.Kind == PlaceKind.Indoor)
        {
            var key = PlaceKey.From(place);
            foreach (var sibling in places.Places.Where(p => p.Id != place.Id && p.Kind == place.Kind && PlaceKey.From(p) == key))
                _placeSwitches[(sibling.Id, PlaceActiveSwitch)] = false;
        }
        _ = places.SetActiveAsync(place.Id, active);
    }

    private void SetPlaceElement(PlaceManager places, PlaceEntryDto place, PlaceElement element, bool enabled)
    {
        _placeSwitches[(place.Id, (int)element)] = enabled;
        _ = places.SetElementEnabledAsync(place.Id, element, enabled);
    }

    private void SetPlaceTitled(PlaceManager places, PlaceEntryDto place, bool isTitled)
    {
        _placeSwitches[(place.Id, PlaceTitleSwitch)] = isTitled;
        _ = places.SetTitledAsync(place.Id, isTitled);
    }

    private void ConsumeCreatedPlace(PlaceNavigation navigation)
    {
        var task = navigation.CreateTask;
        if (task == null || !UiSharedService.TryConsumeUiTask(ref task, _logger, out var created)) return;

        navigation.CreateTask = null;
        if (created == null) return;
        CloseCreateForm(navigation);
        if (navigation.View == PlaceView.List) OpenPlace(navigation, created.Id);
    }

    private static void CloseCreateForm(PlaceNavigation navigation)
    {
        navigation.CreateOpen = false;
        navigation.CreateName = string.Empty;
    }

    private void OpenPlace(PlaceNavigation navigation, Guid placeId)
    {
        navigation.PlaceId = placeId;
        GoToPlaceView(navigation, PlaceView.Detail);
    }

    private void GoToPlaceView(PlaceNavigation navigation, PlaceView view)
    {
        if (view == PlaceView.StagehandOptions) navigation.OptionsOrigin = navigation.View;
        navigation.View = view;
        ClearPlaceErrors();
        _placeConfirm = string.Empty;
        _placeRenamingId = Guid.Empty;
        _placeAudienceDraftFor = Guid.Empty;
        _placeEditorsDraftFor = Guid.Empty;
        _placeTitleDraft = null;
        _placeDecorAddOpen = false;
        _placeDecorDescriptionId = Guid.Empty;
    }

    private void DrawPlaceList(PlaceManager places, PlaceNavigation navigation, PlaceKind kind, PlaceKey? here)
    {
        bool indoor = kind == PlaceKind.Indoor;
        string? blocked = here != null ? null : PlaceCreationBlockedReason(kind);
        if (navigation.CreateOpen && blocked != null) navigation.CreateOpen = false;

        if (DrawHubPageHeader(Loc.Get(indoor ? "Places.Ui.Indoor.Intro" : "Places.Ui.Outdoor.Intro"),
                Loc.Get(indoor ? "Places.Ui.Indoor.New" : "Places.Ui.Outdoor.New"), FontAwesomeIcon.Plus,
                Loc.Get("Places.Ui.Refresh"), FontAwesomeIcon.Sync, out bool refresh, blocked))
            navigation.CreateOpen = !navigation.CreateOpen;
        if (refresh && !places.IsBusy) RefreshPlacesPage(places);
        DrawDecorStatus(places.LastError, _housingScenarioManager!.LastError, _housingShareManager_housing!.LastError);

        if (navigation.CreateOpen && here is { } current) DrawPlaceCreateForm(places, navigation, kind, current);

        var groups = places.Places
            .Where(p => p.Kind == kind)
            .GroupBy(PlaceKey.From)
            .OrderByDescending(g => g.Key != null && g.Key == here)
            .ThenByDescending(g => IsSameArea(g.Key, here))
            .ToList();
        if (groups.Count == 0)
        {
            DrawPlaceListEmpty(places, navigation, kind, blocked);
        }
        else
        {
            bool first = true;
            foreach (var group in groups)
            {
                using var groupId = ImRaii.PushId(group.Key?.GetHashCode() ?? 0);
                DrawPlaceGroupTitle(group.Key is { } key ? places.DescribeKey(key) : Loc.Get("Places.Ui.UnknownAddress"),
                    group.Key != null && group.Key == here, first);
                first = false;
                var entries = group.OrderBy(p => p.CreatedUtc).ToList();
                for (int i = 0; i < entries.Count; i++)
                    DrawPlaceListRow(places, navigation, entries[i], entries.Count > 1, i < entries.Count - 1);
            }
        }

        DrawPlaceVisits(navigation, kind, here);
        DrawPlaceListFooter(navigation, kind);
    }

    private string PlaceCreationBlockedReason(PlaceKind kind)
    {
        if (kind == PlaceKind.Indoor) return Loc.Get("Places.Ui.Indoor.New.Blocked");
        return Loc.Get(_dalamudUtilService.IsInDuty ? "Places.Ui.Outdoor.InDuty" : "Places.Ui.Outdoor.New.Blocked");
    }

    private void DrawPlaceListEmpty(PlaceManager places, PlaceNavigation navigation, PlaceKind kind, string? blocked)
    {
        float padding = PlaceEmptyPadding * ImGuiHelpers.GlobalScale;
        if (!places.IsLoaded)
        {
            if (places.LastError == null) _uiSharedService.DrawEmptyState(PlaceIcon(kind), Loc.Get("Places.Ui.Loading"), string.Empty, topPadding: padding);
            return;
        }
        if (navigation.CreateOpen) return;

        bool indoor = kind == PlaceKind.Indoor;
        string hint = Loc.Get(indoor ? "Places.Ui.Indoor.Empty.Hint" : "Places.Ui.Outdoor.Empty.Hint");
        if (blocked != null) hint += " " + blocked;
        if (_uiSharedService.DrawEmptyState(PlaceIcon(kind), Loc.Get(indoor ? "Places.Ui.Indoor.Empty" : "Places.Ui.Outdoor.Empty"), hint,
                blocked == null ? Loc.Get(indoor ? "Places.Ui.Indoor.New" : "Places.Ui.Outdoor.New") : null, FontAwesomeIcon.Plus, padding))
            navigation.CreateOpen = true;
        ImGuiHelpers.ScaledDummy(16f);
    }

    private static void DrawPlaceGroupTitle(string address, bool here, bool first)
    {
        float pad = LibraryRowPadding * ImGuiHelpers.GlobalScale;
        ImGuiHelpers.ScaledDummy(first ? 2f : 10f);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + pad);
        string hereLabel = here ? " · " + Loc.Get("Places.Ui.YouAreHere") : string.Empty;
        float width = ImGui.GetContentRegionAvail().X - pad - ImGui.CalcTextSize(hereLabel).X;
        string shown = UiSharedService.TruncateToWidth(address, width);
        UiSharedService.ColorText(shown, UiSharedService.ThemeNavText);
        if (shown.Length != address.Length) UiSharedService.AttachToolTip(address);
        if (here)
        {
            ImGui.SameLine(0f, 0f);
            UiSharedService.ColorText(hereLabel, UiSharedService.ThemeAccentSoft);
        }
        ImGuiHelpers.ScaledDummy(1f);
    }

    private void DrawPlaceListRow(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place, bool shared, bool divided)
    {
        bool active = IsPlaceActive(place);
        bool choosable = shared && place.Kind == PlaceKind.Indoor;
        var action = DrawPlaceRow(place.Id.ToString("N"), new PlaceRow(PlaceIcon(place.Kind), PlaceTitle(place), SummarizePlace(places, place, active))
        {
            Openable = true,
            Muted = !active,
            Divided = divided,
            Badge = choosable && active ? Loc.Get("Places.Ui.Shown") : null,
            Button = choosable && !active ? Loc.Get("Places.Ui.Show") : null,
            ButtonTooltip = Loc.Get("Places.Ui.Show.Tooltip"),
        });
        if (action == PlaceRowAction.Open) OpenPlace(navigation, place.Id);
        else if (action == PlaceRowAction.Button) SetPlaceActive(places, place, true);
    }

    private string SummarizePlace(PlaceManager places, PlaceEntryDto place, bool active)
    {
        if (!active) return Loc.Get("Places.Ui.NotShown");

        var enabled = PlaceElementsOf(place).Where(e => IsPlaceElementOn(place, e)).ToList();
        if (enabled.Count == 0) return Loc.Get("Places.Ui.AllOff");

        var snapshot = SnapshotOf(places, place);
        var filled = enabled.Where(e => HasContent(snapshot, e)).Select(e => Loc.Get(PlaceElementShortKey(e))).ToList();
        return filled.Count == 0 ? Loc.Get("Places.Ui.Nothing") : string.Join(", ", filled);
    }

    private static bool HasContent(PlaceSnapshot snapshot, PlaceElement element) => element switch
    {
        PlaceElement.Furniture => snapshot.Furniture.Count > 0,
        PlaceElement.Npc => snapshot.Scenes.Count > 0 || snapshot.Scenarios.Count > 0,
        _ => snapshot.Decors.Count > 0,
    };

    private static string PlaceElementShortKey(PlaceElement element) => element switch
    {
        PlaceElement.Furniture => "Places.Ui.Furniture.Short",
        PlaceElement.Npc => "Places.Ui.Npc.Short",
        _ => "Places.Ui.Decor.Short",
    };

    private static string PlaceSwitchTooltipKey(PlaceElement element, PlaceSnapshot snapshot) => element switch
    {
        PlaceElement.Furniture => "Places.Ui.Switch.Furniture",
        PlaceElement.Npc => snapshot.DecorNpcCount > 0 ? "Places.Ui.Switch.Npc.WithDecors" : "Places.Ui.Switch.Npc",
        _ => "Places.Ui.Switch.Decor",
    };

    private static string PlaceElementTitle(PlaceElement element) => element switch
    {
        PlaceElement.Furniture => Loc.Get("Places.Ui.Furniture"),
        PlaceElement.Npc => Loc.Get("Places.Ui.Npc"),
        _ => Loc.Get("Places.Ui.Decor"),
    };

    private static FontAwesomeIcon PlaceElementIcon(PlaceElement element) => element switch
    {
        PlaceElement.Furniture => FontAwesomeIcon.Couch,
        PlaceElement.Npc => FontAwesomeIcon.Users,
        _ => FontAwesomeIcon.Cubes,
    };

    private void DrawPlaceCreateForm(PlaceManager places, PlaceNavigation navigation, PlaceKind kind, PlaceKey here)
    {
        bool indoor = kind == PlaceKind.Indoor;
        UiSharedService.BeginSectionCard(Loc.Get(indoor ? "Places.Ui.Indoor.New" : "Places.Ui.Outdoor.New"), PlaceIcon(kind));
        using var formId = ImRaii.PushId("placeCreate");
        DrawDecorFieldLabel(Loc.Get("Places.Ui.Name"));
        ImGui.SetNextItemWidth(PlaceFieldWidth());
        string name = navigation.CreateName;
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        bool submitted = ImGui.InputTextWithHint("##name", Loc.Get("Places.Ui.Name.Hint"), ref name, PlaceNameBufferSize, ImGuiInputTextFlags.EnterReturnsTrue);
        navigation.CreateName = name;
        UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Name.Visible"), ImGuiColors.DalamudGrey);
        UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.CurrentPlace", places.DescribeKey(here)), ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(4f);

        string? problem = PlaceNameProblem(name);
        bool canCreate = problem == null && navigation.CreateTask == null;
        bool confirmed = DrawHubFormFooter(name.Length > 0 ? problem : null, Loc.Get("Common.Cancel"), Loc.Get("Places.Ui.Create"),
            FontAwesomeIcon.Check, canCreate, null, out bool cancelled);
        if ((confirmed || submitted) && canCreate)
        {
            var stage = CurrentStageLocation();
            if (stage is { } located && PlaceKey.From(located)?.Kind != kind) stage = null;
            navigation.CreateTask = places.CreateAsync(kind, name, CurrentLocationFor(kind), stage);
        }
        if (cancelled) CloseCreateForm(navigation);
        UiSharedService.EndSectionCard();
    }

    private static string? PlaceNameProblem(string name) => NameProblem(PlaceTitleText.Typed(name), PlaceManager.MaxNameLength);

    private static string? NameProblem(string fullName, int maxLength, bool hasRegionField = false)
    {
        if (fullName.Length == 0) return Loc.Get("Places.Ui.Name.Required");
        if (fullName.Length <= maxLength) return null;

        bool hasRegion = hasRegionField && PlaceTitleText.Split(fullName).Region.Length > 0;
        int link = hasRegion ? PlaceTitleText.Separator.Length : 0;
        return Loc.Get(hasRegion ? "Places.Ui.Name.TooLong.WithRegion" : "Places.Ui.Name.TooLong", fullName.Length - link, maxLength - link);
    }

    private static float PlaceFieldWidth() => MathF.Min(StageFieldWidth * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X);

    private void DrawPlaceListFooter(PlaceNavigation navigation, PlaceKind kind)
    {
        ImGuiHelpers.ScaledDummy(8f);
        int delegated = DelegatedScenarios(kind).Count + DelegatedDecors(kind).Count;
        if (delegated > 0 || LooseScenarios(kind).Count > 0)
        {
            string title = Loc.Get(delegated > 0 ? "Places.Ui.Shared" : LooseTitleKey(kind));
            string subtitle = delegated > 0 ? Loc.Get("Places.Ui.Shared.Count", delegated) : Loc.Get(LooseTooltipKey(kind));
            if (DrawPlaceRow("sharedWithMe", new PlaceRow(FontAwesomeIcon.UserShield, title, subtitle) { Openable = true, Muted = true }) == PlaceRowAction.Open)
                GoToPlaceView(navigation, PlaceView.SharedWithMe);
        }
        DrawPlaceOptionRows(navigation);
    }

    private void DrawPlaceOptionRows(PlaceNavigation navigation)
    {
        if (DrawPlaceRow("arrivalOptions", new PlaceRow(FontAwesomeIcon.Bell, Loc.Get("Arrival.Options"), Loc.Get("Arrival.Options.Subtitle", Loc.Get(ArrivalModeKey(_mareConfigService.Current.ArrivalOfferMode)))) { Openable = true, Muted = true }) == PlaceRowAction.Open)
            GoToPlaceView(navigation, PlaceView.ArrivalOptions);
        DrawStagehandOptionsRow(navigation);
    }

    private void DrawStagehandOptionsRow(PlaceNavigation navigation)
    {
        string? missing = _uiSharedService.StagehandRequirement;
        if (DrawPlaceRow("stagehandOptions", new PlaceRow(FontAwesomeIcon.SlidersH, Loc.Get("Places.Ui.StagehandOptions"), missing ?? Loc.Get("Places.Ui.StagehandOptions.Subtitle"))
            { Openable = true, Muted = true, Unavailable = missing != null }) == PlaceRowAction.Open)
            GoToPlaceView(navigation, PlaceView.StagehandOptions);
    }

    private void DrawPlaceDetail(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place, PlaceKey? here)
    {
        bool indoor = place.Kind == PlaceKind.Indoor;
        if (DrawPlaceBack(Loc.Get(indoor ? "CharaDataHub.Nav.Indoor" : "CharaDataHub.Nav.Outdoor")))
        {
            GoToPlaceView(navigation, PlaceView.List);
            return;
        }
        DrawPlaceHeading(places, place, here);
        DrawPlaceErrors(places.LastError);

        var snapshot = SnapshotOf(places, place);
        var key = PlaceKey.From(place);
        bool active = IsPlaceActive(place);
        bool shared = indoor && places.Places.Any(p => p.Id != place.Id && p.Kind == place.Kind && PlaceKey.From(p) == key);
        if (shared || !place.IsActive)
        {
            BeginPlainCard();
            if (DrawPlaceRow("active", new PlaceRow(FontAwesomeIcon.Eye, Loc.Get(indoor ? "Places.Ui.Indoor.Active" : "Places.Ui.Outdoor.Active"), Loc.Get("Places.Ui.Active.Subtitle")) { Switch = active }) == PlaceRowAction.Toggle)
                SetPlaceActive(places, place, !active);
            EndPlainCard();
        }

        BeginPlainCard();
        if (PlaceElementsOf(place).Contains(PlaceElement.Furniture))
            DrawPlaceElementRow(places, navigation, place, PlaceElement.Furniture, DescribeFurniture(place, snapshot), PlaceView.Furniture, active, true);
        DrawPlaceElementRow(places, navigation, place, PlaceElement.Npc, DescribeNpcs(snapshot), PlaceView.Npc, active, true);
        DrawPlaceElementRow(places, navigation, place, PlaceElement.Decor, DescribeDecors(snapshot), PlaceView.Decor, active, false);
        EndPlainCard();

        DrawPlaceTitleRow(places, navigation, place);
        BeginPlainCard();
        if (DrawPlaceRow("audience", new PlaceRow(FontAwesomeIcon.UserFriends, Loc.Get("Places.Ui.Audience"), DescribeAudience(place)) { Openable = true, Divided = true }) == PlaceRowAction.Open)
            GoToPlaceView(navigation, PlaceView.Audience);
        DrawPlaceCoEditingRow(navigation, place);
        EndPlainCard();

        if (snapshot.StrayCount > 0)
        {
            BeginPlainCard();
            if (DrawPlaceRow("strays", new PlaceRow(FontAwesomeIcon.FolderPlus, FormatCount("Places.Ui.Strays", snapshot.StrayCount), Loc.Get("Places.Ui.Strays.Subtitle"))
                {
                    Button = Loc.Get("Places.Ui.Strays.Add"),
                    ButtonDisabled = places.IsBusy,
                    Muted = true,
                }) == PlaceRowAction.Button)
                _ = places.AdoptStraysAsync(place.Id);
            EndPlainCard();
        }

        DrawPlaceDeletion(places, navigation, place);
    }

    private void MarkPlaceTitleCovered()
    {
        if (_placeTitles == null) return;

        var window = ImGuiP.GetCurrentWindow().RootWindow;
        var viewport = ImGui.GetMainViewport();
        if (PlaceTitleLayout.IsCoveredBy(window.Pos, window.Size, viewport.Pos, viewport.Size)) _placeTitles.MarkCovered(Environment.TickCount64);
    }

    private void DrawPlaceElementRow(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place, PlaceElement element,
        string subtitle, PlaceView settings, bool placeActive, bool divided)
    {
        bool on = IsPlaceElementOn(place, element);
        var snapshot = SnapshotOf(places, place);
        string? missing = MissingPluginFor(element);
        bool isBlocked = missing != null && snapshot.Decors.Count == 0;
        var action = DrawPlaceRow(element.ToString(), new PlaceRow(PlaceElementIcon(element), PlaceElementTitle(element), missing ?? subtitle)
        {
            Openable = true,
            Switch = on,
            SwitchDisabled = isBlocked,
            SwitchTooltip = isBlocked ? missing : Loc.Get(PlaceSwitchTooltipKey(element, snapshot)),
            Muted = !on || !placeActive,
            Unavailable = missing != null,
            Detail = missing != null && !isBlocked ? subtitle : string.Empty,
            Divided = divided,
        });
        if (action == PlaceRowAction.Toggle) SetPlaceElement(places, place, element, !on);
        else if (action == PlaceRowAction.Open) GoToPlaceView(navigation, settings);
    }

    private string? MissingPluginFor(PlaceElement element) => element == PlaceElement.Decor ? _uiSharedService.StagehandRequirement : null;

    private void DrawPlaceHeading(PlaceManager places, PlaceEntryDto place, PlaceKey? here)
    {
        float scale = ImGuiHelpers.GlobalScale;
        using var indent = ImRaii.PushIndent(HubPagePadding * scale, false);
        if (_placeRenamingId == place.Id)
        {
            DrawPlaceRename(places, place);
        }
        else
        {
            string name = PlaceTitle(place);
            var pencil = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.PencilAlt);
            float width = ImGui.GetContentRegionAvail().X - pencil.X - ImGui.GetStyle().ItemSpacing.X * 2f - HubPagePadding * scale;
            string shown;
            float textHeight;
            using (_uiSharedService.UidFont.Push())
            {
                shown = UiSharedService.TruncateToWidth(name, width);
                textHeight = ImGui.GetTextLineHeight();
            }
            float rowY = ImGui.GetCursorPosY();
            _uiSharedService.BigText(shown);
            if (shown.Length != name.Length) UiSharedService.AttachToolTip(name);
            ImGui.SameLine();
            ImGui.SetCursorPosY(rowY + MathF.Max(0f, (textHeight - pencil.Y) / 2f));
            if (_uiSharedService.IconButton(FontAwesomeIcon.PencilAlt))
            {
                _placeRenamingId = place.Id;
                _placeRenameText = PlaceTitleText.WithoutMark(place.Name);
                _placeRenameFocus = true;
            }
            UiSharedService.AttachToolTip(Loc.Get("Places.Ui.Rename") + "\n" + Loc.Get("Places.Ui.Name.Visible"));
            ImGui.SetCursorPosY(MathF.Max(ImGui.GetCursorPosY(), rowY + textHeight + ImGui.GetStyle().ItemSpacing.Y));
        }

        string address = DescribePlaceAddress(places, place);
        if (here != null && PlaceKey.From(place) == here) address += " · " + Loc.Get("Places.Ui.YouAreHere");
        UiSharedService.ColorTextWrapped(address, ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(4f);
    }

    private void DrawPlaceRename(PlaceManager places, PlaceEntryDto place)
    {
        string save = Loc.Get("Common.Save");
        string cancel = Loc.Get("Common.Cancel");
        float buttons = CapsuleButton.MeasureWidth(save) + CapsuleButton.MeasureWidth(cancel) + ImGui.GetStyle().ItemSpacing.X * 3f;
        ImGui.SetNextItemWidth(MathF.Max(120f * ImGuiHelpers.GlobalScale, MathF.Min(StageFieldWidth * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - buttons)));
        if (_placeRenameFocus)
        {
            ImGui.SetKeyboardFocusHere();
            _placeRenameFocus = false;
        }
        bool submitted = ImGui.InputText("##placeRename", ref _placeRenameText, PlaceNameBufferSize, ImGuiInputTextFlags.EnterReturnsTrue);
        CapsuleButton.ContinueRow(buttons);
        if (CapsuleButton.DrawInline(cancel)) _placeRenamingId = Guid.Empty;
        ImGui.SameLine();
        string? problem = PlaceNameProblem(_placeRenameText);
        using (ImRaii.Disabled(problem != null))
            submitted |= CapsuleButton.DrawInline(save);
        if (problem != null)
        {
            UiSharedService.ColorTextWrapped(problem, ImGuiColors.DalamudYellow);
            return;
        }
        if (!submitted) return;

        if (!string.Equals(PlaceTitleText.Typed(_placeRenameText), PlaceTitleText.WithoutMark(place.Name), StringComparison.Ordinal))
            _ = places.RenameAsync(place.Id, _placeRenameText);
        _placeRenamingId = Guid.Empty;
    }

    private void DrawPlaceDeletion(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place)
    {
        bool indoor = place.Kind == PlaceKind.Indoor;
        string label = Loc.Get(indoor ? "Places.Ui.Indoor.Delete" : "Places.Ui.Outdoor.Delete");
        string confirmId = "place" + place.Id.ToString("N");
        ImGuiHelpers.ScaledDummy(6f);
        if (!string.Equals(_placeConfirm, confirmId, StringComparison.Ordinal))
        {
            using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
            if (CapsuleButton.Draw(label, FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive)) _placeConfirm = confirmId;
            return;
        }

        UiSharedService.BeginSectionCard(label, FontAwesomeIcon.Trash);
        if (places.IsPublishing) UiSharedService.ColorTextWrapped(Loc.Get("Places.Error.Publishing"), ImGuiColors.DalamudYellow);
        if (DrawPlaceConfirm(confirmId, Loc.Get(indoor ? "Places.Ui.Indoor.Delete.Confirm" : "Places.Ui.Outdoor.Delete.Confirm", PlaceTitle(place)),
                Loc.Get("Places.Ui.Delete"), !places.IsBusy && !places.IsPublishing))
        {
            GoToPlaceView(navigation, PlaceView.List);
            _ = places.DeleteAsync(place.Id);
        }
        UiSharedService.EndSectionCard();
    }

    private bool DrawPlaceConfirm(string id, string text, string confirmLabel, bool enabled, CapsuleButtonRole role = CapsuleButtonRole.Destructive)
    {
        if (!string.Equals(_placeConfirm, id, StringComparison.Ordinal)) return false;

        using var pushId = ImRaii.PushId("confirm" + id);
        UiSharedService.ColorTextWrapped(text, ImGuiColors.DalamudWhite,
            ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - HubPagePadding * ImGuiHelpers.GlobalScale);
        ImGuiHelpers.ScaledDummy(2f);
        if (CapsuleButton.DrawInline(Loc.Get("Common.Cancel"))) _placeConfirm = string.Empty;
        CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(confirmLabel));
        bool confirmed;
        using (ImRaii.Disabled(!enabled))
            confirmed = CapsuleButton.DrawInline(confirmLabel, role: role) && enabled;
        ImGuiHelpers.ScaledDummy(4f);
        if (confirmed) _placeConfirm = string.Empty;
        return confirmed;
    }

    private static string FormatCount(string key, int count)
        => count == 1 ? Loc.Get(key + ".One", count) : Loc.Get(key + ".Many", count);

    private static string FormatPlaceDate(DateTime utc) => utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
}
