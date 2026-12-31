using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Stagehand.Api;
using System.Numerics;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.API.Dto.HousingShare;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private const float TitleSliderWidth = 260f;
    private Guid _placeScanId;
    private bool _placeDisableSourceMods;
    private (Guid PlaceId, PlaceTitleText Title)? _placeTitleDraft;
    private Guid _placeAudienceDraftFor;
    private PlaceAudience _placeAudienceDraft;
    private readonly List<string> _placeAudienceIndividuals = [];
    private readonly List<string> _placeAudienceSyncshells = [];
    private bool _placeDecorAddOpen;
    private string _placeDecorFilename = string.Empty;
    private string _placeDecorDescription = string.Empty;
    private Guid _placeDecorDescriptionId;
    private string _placeDecorDescriptionEdit = string.Empty;
    private ElsewhereSnapshot _elsewhere = new(Guid.Empty, [], [], 0, 0);
    private List<HousingScenarioEntryDto> _looseScenarios = [];
    private long _looseScenariosAt = -PlaceSnapshotLifetimeMs;

    private sealed record ElsewhereSnapshot(Guid PlaceId, List<HousingNpcScenario> Scenes, List<HousingScenarioEntryDto> Shares, int Count, long TakenAt);

    private static bool IsSameArea(PlaceKey? left, PlaceKey? right) => left is { } first && right is { } second && first.Area == second.Area;

    private bool IsAtPlace(PlaceEntryDto place) => IsSameArea(PlaceKey.From(place), PlaceKey.From(_housingLocationPoll.Poll(_logger)));

    private bool IsPlaceElementShown(PlaceEntryDto place, PlaceElement element) => IsPlaceActive(place) && IsPlaceElementOn(place, element);

    private HashSet<Guid> PlacesSharingArea(PlaceManager places, PlaceEntryDto place, PlaceElement element)
    {
        HashSet<Guid> ids = [place.Id];
        if (place.Kind == PlaceKind.Indoor || !IsPlaceElementShown(place, element)) return ids;

        var key = PlaceKey.From(place);
        foreach (var other in places.Places)
        {
            if (other.Kind == place.Kind && IsPlaceElementShown(other, element) && IsSameArea(PlaceKey.From(other), key)) ids.Add(other.Id);
        }
        return ids;
    }

    private (List<string> Individuals, List<string> Syncshells) PlacePublishAccess(PlaceEntryDto place, IReadOnlyList<string>? individuals, IReadOnlyList<string>? syncshells)
        => _placeManager!.PublishAccessOf(place, individuals, syncshells);

    private bool DrawPlaceSettingsHeader(PlaceNavigation navigation, PlaceEntryDto place, string title, string? subtitle, PlaceView back = PlaceView.Detail, string? backLabel = null)
    {
        if (DrawPlaceBack(backLabel ?? PlaceTitle(place)))
        {
            GoToPlaceView(navigation, back);
            return true;
        }
        DrawPlaceSubheading(title, subtitle);
        return false;
    }

    private string DescribeFurniture(PlaceEntryDto place, PlaceSnapshot snapshot)
    {
        var scanner = _housingScanner;
        if (scanner != null && _placeScanId == place.Id && (scanner.IsScanning || snapshot.Furniture.Count == 0) && scanner.CollectedFurnitureCount > 0)
            return FormatCount("Places.Ui.Furniture.Scanned", scanner.CollectedFurnitureCount);
        return LatestFurniture(snapshot) is { } share
            ? Loc.Get("Places.Ui.PublishedOn", FormatPlaceDate(share.UpdatedUtc ?? share.CreatedUtc))
            : Loc.Get("Places.Ui.Nothing");
    }

    private static HousingShareEntryDto? LatestFurniture(PlaceSnapshot snapshot) => snapshot.Furniture.MaxBy(s => s.CreatedUtc);

    private static string DescribeAccess(IReadOnlyCollection<string> individuals, IReadOnlyCollection<string> syncshells)
        => Loc.Get("Places.Ui.Access", individuals.Count + syncshells.Count == 0
            ? Loc.Get("Places.Ui.Audience.Everyone")
            : Loc.Get("Places.Ui.Audience.Chosen.Summary", individuals.Count, syncshells.Count));

    private static string? DescribeShare(PlaceEntryDto place, string? description, IReadOnlyCollection<string> individuals, IReadOnlyCollection<string> syncshells)
    {
        string? shown = string.IsNullOrWhiteSpace(description) ? null : description;
        if (place.Audience != PlaceAudience.AsPublished) return shown;
        string access = DescribeAccess(individuals, syncshells);
        return shown == null ? access : shown + "\n" + access;
    }

    private static string DescribeAuthor(string character) => character.Length == 0 ? string.Empty : Loc.Get("Places.Ui.Author", character);

    private void DrawPlaceFurniture(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place)
    {
        var manager = _housingShareManager_housing!;
        var snapshot = SnapshotOf(places, place);
        if (DrawPlaceSettingsHeader(navigation, place, Loc.Get("Places.Ui.Furniture"),
                Loc.Get(place.Kind == PlaceKind.Indoor ? "Places.Ui.Furniture.Intro" : "Places.Ui.Furniture.Intro.Outdoor"))) return;
        DrawPlaceErrors(manager.LastError);

        var latest = LatestFurniture(snapshot);
        if (snapshot.Furniture.Count > 0)
        {
            var competing = PlacesSharingArea(places, place, PlaceElement.Furniture);
            var shown = manager.OwnShares.Where(s => s.PlaceId is { } id && competing.Contains(id)).MaxBy(s => s.CreatedUtc)?.Id;
            BeginPlainCard();
            for (int i = 0; i < snapshot.Furniture.Count; i++)
                DrawPlaceFurnitureRow(manager, place, snapshot.Furniture[i], snapshot.Furniture[i].Id == shown, i < snapshot.Furniture.Count - 1);
            EndPlainCard();
        }

        UiSharedService.BeginSectionCard(Loc.Get(latest == null ? "Places.Ui.Furniture.Publish" : "Places.Ui.Furniture.Update"), FontAwesomeIcon.Search);
        DrawPlaceFurnitureScan(manager, place, latest);
        UiSharedService.EndSectionCard();
    }

    private void DrawPlaceFurnitureRow(HousingShareManager manager, PlaceEntryDto place, HousingShareEntryDto share, bool shown, bool divided)
    {
        string confirmId = "furniture" + share.Id.ToString("N");
        bool applied = manager.IsApplied && manager.AppliedShareId == share.Id;
        DrawPlaceRow(confirmId, new PlaceRow(FontAwesomeIcon.Couch, Loc.Get("Places.Ui.Furniture.Published"),
            shown ? Loc.Get("Places.Ui.PublishedOn", FormatPlaceDate(share.UpdatedUtc ?? share.CreatedUtc)) : Loc.Get("Places.Ui.Furniture.Superseded"))
        {
            Divided = divided,
            Muted = !shown || !IsPlaceElementShown(place, PlaceElement.Furniture),
            Tooltip = DescribeShare(place, share.Description, share.AllowedIndividuals, share.AllowedSyncshells),
            Menu = () =>
            {
                if (applied && PlaceMenuRow(FontAwesomeIcon.EyeSlash, Loc.Get("Places.Ui.RemoveFromMyScreen"), "hide", !manager.IsBusy))
                    _ = RemoveAppliedFurnitureAsync(manager);
                if (PlaceMenuRow(FontAwesomeIcon.Trash, Loc.Get("Places.Ui.Unpublish"), "delete", !manager.IsBusy, destructive: true))
                    _placeConfirm = confirmId;
            },
        });
        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        if (DrawPlaceConfirm(confirmId, Loc.Get("Places.Ui.Furniture.Unpublish.Confirm"), Loc.Get("Places.Ui.Unpublish"), !manager.IsBusy))
            _ = manager.DeleteAsync(share.Id);
    }

    private async Task RemoveAppliedFurnitureAsync(HousingShareManager manager)
    {
        await RunLibraryTask(async () =>
        {
            await manager.RemoveAppliedModsAsync().ConfigureAwait(false);
            await manager.RedrawPreviouslyModdedFurnitureAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private void DrawPlaceFurnitureScan(HousingShareManager manager, PlaceEntryDto place, HousingShareEntryDto? existing)
    {
        var scanner = _housingScanner;
        if (scanner == null) return;
        if (!IsAtPlace(place))
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Furniture.NotHere"), ImGuiColors.DalamudGrey);
            return;
        }

        bool editing = _dalamudUtilService.IsInHousingMode;
        int count = _placeScanId == place.Id ? scanner.CollectedFurnitureCount : 0;
        if (!editing) UiSharedService.DrawNotice(Loc.Get("Places.Ui.Furniture.NeedHousingMode"), ImGuiColors.DalamudYellow);
        UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Furniture.DefaultCollection"), ImGuiColors.DalamudGrey);
        _uiSharedService.DrawHelpText(Loc.Get("HousingShare.Warning.DefaultCollection"));
        ImGuiHelpers.ScaledDummy(2f);

        if (scanner.IsScanning)
        {
            if (CapsuleButton.Draw(Loc.Get("HousingShare.StopScan"), FontAwesomeIcon.Stop)) scanner.StopScan();
        }
        else
        {
            using (ImRaii.Disabled(!editing))
            {
                if (CapsuleButton.Draw(Loc.Get(count > 0 ? "Places.Ui.Furniture.ScanAgain" : "Places.Ui.Furniture.Scan"), FontAwesomeIcon.Search))
                {
                    _placeScanId = place.Id;
                    manager.DismissChoice();
                    scanner.StartScan(CurrentLocationFor(place.Kind), manager.OwnShares.Select(s => s.Id).ToHashSet());
                }
            }
        }

        if (scanner.IsScanning && count == 0) UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Furniture.Scanning"), ImGuiColors.DalamudGrey);
        else if (!scanner.IsScanning && count == 0 && _placeScanId == place.Id && scanner.HasFoundNothing) UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Furniture.NothingFound"), ImGuiColors.DalamudYellow);
        if (count == 0) return;

        UiSharedService.ColorText(FormatCount("Places.Ui.Furniture.Scanned", count), ImGuiColors.HealerGreen);
        ImGuiHelpers.ScaledDummy(2f);
        ToggleSwitch.Draw(Loc.Get("HousingShare.DisableSourceAfterPublish"), ref _placeDisableSourceMods);
        _uiSharedService.DrawHelpText(Loc.Get("HousingShare.DisableSourceAfterPublish.Help"));
        ImGuiHelpers.ScaledDummy(4f);

        bool canPublish = editing && !manager.IsBusy;
        if (existing != null && manager.PendingChoice is { } choice && choice.ShareId == existing.Id)
        {
            bool isReadable = choice.Count > 0;
            var answer = isReadable
                ? DrawConflictPrompt(FormatCount("Places.Ui.Furniture.Missing", choice.Count), Loc.Get("Places.Ui.Furniture.Missing.Remove"), canPublish, canPublish, Loc.Get("Places.Ui.Furniture.Missing.Keep"))
                : DrawConflictPrompt(Loc.Get("Places.Ui.Furniture.Unreadable"), string.Empty, canPublish, canForce: false, Loc.Get("Places.Ui.Furniture.Unreadable.Replace"));
            if (answer == ConflictChoice.Cancel) manager.DismissChoice();
            else if (answer != ConflictChoice.None)
                _ = PublishPlaceFurnitureAsync(manager, place, existing, isReadable && answer == ConflictChoice.Retrieve ? MissingFurniture.Keep : MissingFurniture.Remove);
            return;
        }

        using (ImRaii.Disabled(!canPublish))
        {
            if (CapsuleButton.Draw(Loc.Get(existing == null ? "Places.Ui.Publish" : "Places.Ui.Update"), FontAwesomeIcon.Upload) && canPublish)
                _ = PublishPlaceFurnitureAsync(manager, place, existing, MissingFurniture.Ask);
        }
    }

    private async Task PublishPlaceFurnitureAsync(HousingShareManager manager, PlaceEntryDto place, HousingShareEntryDto? existing, MissingFurniture missingFurniture)
    {
        await RunLibraryTask(async () =>
        {
            var (individuals, syncshells) = PlacePublishAccess(place, existing?.AllowedIndividuals, existing?.AllowedSyncshells);
            if (await manager.PublishAsync(existing?.Location ?? CurrentLocationFor(place.Kind), PlaceTitle(place), individuals, syncshells,
                    disableSourceMods: _placeDisableSourceMods, existingShareId: existing?.Id, placeId: place.Id, missingFurniture: missingFurniture).ConfigureAwait(false))
                _placeDisableSourceMods = false;
        }).ConfigureAwait(false);
    }

    private static string DescribeNpcs(PlaceSnapshot snapshot)
    {
        int count = snapshot.Scenes.Sum(s => s.Entries.Count);
        if (count == 0) return Loc.Get(snapshot.Scenarios.Count > 0 ? "Places.Ui.Npc.PublishedElsewhere" : "Places.Ui.Nothing");
        return snapshot.Scenarios.Count == 0 ? FormatNpcCount(count) + " · " + Loc.Get("Places.Ui.NotPublished") : FormatNpcCount(count);
    }

    private int CountDecorNpcs(StageShareEntryDto entry)
        => _decorNpcService is { } service && _stageShareManager?.GetSourceFile(entry.Id) is { } path ? service.CountForSource(path) : 0;

    private void DrawPlaceNpcs(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place)
    {
        var manager = _housingScenarioManager!;
        var service = _housingNpcScenarioService;
        if (service == null) return;
        var snapshot = SnapshotOf(places, place);
        string intro = Loc.Get("Places.Ui.Npc.Intro") + " " + Loc.Get("DecorNpc.Crowded", StageNpcLimits.CrowdedCount);
        if (DrawPlaceSettingsHeader(navigation, place, Loc.Get("Places.Ui.Npc"), intro)) return;
        DrawPublicationStatus(manager.PublishAnyway, manager.ClearError, manager.IsBusy, manager.LastError);

        string? blocked = PlaceNpcBlockedReason(place);
        string? editBlocked = PlaceNpcBlockedReason(place, isPublished: true);
        var areaPlaces = PlacesSharingArea(places, place, PlaceElement.Npc);
        var competing = manager.OwnShares.Where(s => s.PlaceId is { } id && areaPlaces.Contains(id)).ToList();
        var latest = competing.MaxBy(s => s.CreatedUtc);
        bool seesOther = latest != null && snapshot.Scenes.Any(s => s is { Enabled: true, HiddenByPlace: false, Entries.Count: > 0 } && PlaceImportPolicy.LinkedShareOf(s) != latest.Id);
        Guid? shown = (competing.Count > 1 || seesOther) && IsPlaceElementShown(place, PlaceElement.Npc) ? latest?.Id : null;
        if (snapshot.Scenes.Count > 0 || snapshot.Scenarios.Count > 0)
        {
            var remaining = snapshot.Scenarios.ToList();
            BeginPlainCard();
            for (int i = 0; i < snapshot.Scenes.Count; i++)
            {
                var scene = snapshot.Scenes[i];
                var share = FindSceneShare(remaining, scene);
                if (share != null) remaining.Remove(share);
                DrawPlaceSceneRow(place, scene, share, IsPlaceElementShown(place, PlaceElement.Npc) ? latest : null, share == null ? blocked : editBlocked, share != null && share.Id == shown, i < snapshot.Scenes.Count - 1 || remaining.Count > 0);
            }
            for (int i = 0; i < remaining.Count; i++)
                DrawPlaceRemoteSceneRow(place, remaining[i], editBlocked, remaining[i].Id == shown, i < remaining.Count - 1);
            EndPlainCard();
        }

        using (ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false))
        {
            if (competing.Count > 1 || shown != null)
                UiSharedService.ColorTextWrapped(Loc.Get(place.Kind == PlaceKind.Indoor ? "Places.Ui.Npc.OnlyLatest" : "Places.Ui.Npc.OnlyLatest.Outdoor"), ImGuiColors.DalamudGrey);
            if (blocked != null) UiSharedService.ColorTextWrapped(blocked, ImGuiColors.DalamudGrey);
            using (ImRaii.Disabled(blocked != null))
            {
                if (CapsuleButton.Draw(Loc.Get("Places.Ui.Npc.Create"), FontAwesomeIcon.Plus) && blocked == null)
                    _ = CreatePlaceSceneAsync(places, service, place);
            }
        }

        if (place.Kind != PlaceKind.Indoor) return;
        int elsewhere = ElsewhereOf(service, place).Count;
        if (elsewhere == 0) return;
        ImGuiHelpers.ScaledDummy(8f);
        if (DrawPlaceRow("elsewhere", new PlaceRow(FontAwesomeIcon.PeopleCarry, Loc.Get("Places.Ui.Npc.Elsewhere"), FormatCount("Places.Ui.Npc.Elsewhere.Count", elsewhere))
            { Openable = true, Muted = true }) == PlaceRowAction.Open)
            GoToPlaceView(navigation, PlaceView.NpcElsewhere);
    }

    private string? PlaceNpcBlockedReason(PlaceEntryDto place, bool isPublished = false)
    {
        if (!IsAtPlace(place)) return Loc.Get("Places.Ui.Npc.NotHere");
        if (place.Kind == PlaceKind.Outdoor)
        {
            if (_dalamudUtilService.IsInDuty) return Loc.Get("Places.Ui.Outdoor.InDuty");
            return !isPublished && _housingNpcScenarioService?.IsOffOwnGround() == true ? HousingGroundService.PlacementHint : null;
        }
        return isPublished || _dalamudUtilService.OwnsCurrentHouse() ? null : Loc.Get("Places.Ui.Npc.NotOwner");
    }

    private static HousingScenarioEntryDto? FindSceneShare(IEnumerable<HousingScenarioEntryDto> shares, HousingNpcScenario scene)
        => Guid.TryParseExact(scene.LinkedShareId, "N", out var id) ? shares.FirstOrDefault(s => s.Id == id) : null;

    private async Task CreatePlaceSceneAsync(PlaceManager places, HousingNpcScenarioService service, PlaceEntryDto place)
    {
        string title = PlaceTitle(place);
        await RunLibraryTask(async () =>
        {
            string? sceneId = await service.CreateSceneAsync(title).ConfigureAwait(false);
            if (sceneId == null) return;
            await places.AssignSceneAsync(sceneId, place.Id).ConfigureAwait(false);
            Mediator.Publish(new OpenHousingNpcEditorMessage(sceneId));
        }).ConfigureAwait(false);
    }

    private void DrawPlaceSceneRow(PlaceEntryDto place, HousingNpcScenario scene, HousingScenarioEntryDto? share, HousingScenarioEntryDto? latest, string? blocked, bool shown, bool divided)
    {
        var manager = _housingScenarioManager!;
        string confirmId = "scene" + scene.Id;
        string publishId = "publish" + scene.Id;
        bool conflict = share != null && manager.ConflictShareId == share.Id && !string.IsNullOrEmpty(manager.LastError);
        string? publishBlocked = blocked ?? (scene.Entries.Count == 0 ? Loc.Get("HousingScenario.Error.EmptyScene") : null);
        string state = share == null ? Loc.Get("Places.Ui.NotPublished") : Loc.Get("Places.Ui.PublishedOn", FormatPlaceDate(share.UpdatedUtc ?? share.CreatedUtc));
        string author = share == null ? string.Empty : DescribeAuthor(manager.AuthorOf(share.Id));
        bool newer = share != null && manager.IsOnlineNewer(scene);
        string editor = FormatPairLabel(share?.LastEditorUid ?? string.Empty);
        if (share != null && editor.Length > 0) state = Loc.Get("Places.Ui.CoEdit.EditedBy", editor, FormatPlaceDate(share.UpdatedUtc ?? share.CreatedUtc));
        else if (newer) state = Loc.Get("Places.Ui.CoEdit.Copy.Outdated");
        bool edited = share != null && !newer && scene.EditedSincePublish;
        bool retrieves = newer || (share != null && scene.Entries.Count == 0);
        if (edited) state = Loc.Get("Places.Ui.Decor.Pending");
        var session = share != null && manager.IsInSession(share.Id) ? manager.Session : null;
        bool needsAttention = newer || edited;
        if (session != null)
        {
            (state, needsAttention) = session.Describe();
            (conflict, newer, edited, retrieves) = (false, false, false, false);
        }
        if (session == null && author.Length > 0) state += " · " + author;
        if (!scene.Enabled) state += " · " + Loc.Get("Places.Ui.Npc.TurnedOff");
        string buttonLabel = Loc.Get(share == null ? "Places.Ui.Publish" : "Places.Ui.Update");
        string mainLabel = retrieves ? Loc.Get(newer ? "Places.Ui.CoEdit.RetrieveVersion" : "Places.Ui.CoEdit.Retrieve") : buttonLabel;
        string? mainTooltip = retrieves ? null : publishBlocked;
        if (session != null) (mainLabel, mainTooltip) = (Loc.Get("Places.Ui.Session.Leave"), Loc.Get("Places.Ui.Session.Npc.Leave.Tooltip"));

        var action = DrawPlaceRow(confirmId, new PlaceRow(FontAwesomeIcon.Users, scene.Title, FormatNpcCount(scene.Entries.Count) + " · " + state)
        {
            Openable = blocked == null,
            Divided = divided,
            Muted = !scene.Enabled || scene.HiddenByPlace,
            Badge = shown ? Loc.Get("Places.Ui.Npc.Seen") : null,
            Tooltip = share == null ? null : DescribeShare(place, author, share.AllowedIndividuals, share.AllowedSyncshells),
            SubtitleColor = needsAttention ? ImGuiColors.DalamudYellow : null,
            ButtonRole = edited ? CapsuleButtonRole.Warning : CapsuleButtonRole.Normal,
            Button = conflict ? null : mainLabel,
            ButtonDisabled = (session == null && !retrieves && publishBlocked != null) || manager.IsBusy,
            ButtonTooltip = mainTooltip,
            Menu = () =>
            {
                if (newer && !conflict && PlaceMenuRow(FontAwesomeIcon.Upload, buttonLabel, "update", publishBlocked == null && !manager.IsBusy, publishBlocked))
                    PublishPlaceScene(place, scene, share, overwriteRemote: false);
                if (share != null && session == null && !newer && !conflict && PlaceMenuRow(FontAwesomeIcon.Download, Loc.Get("Places.Ui.CoEdit.RetrieveOnline"), "retrieve", !manager.IsBusy))
                    _placeConfirm = SceneRetrieveId(scene.Id);
                DrawPlaceSceneMenu(scene, share, blocked, confirmId);
            },
        });

        if (action == PlaceRowAction.Open) Mediator.Publish(new OpenHousingNpcEditorMessage(scene.Id));
        else if (action == PlaceRowAction.Button && session != null) _ = RunLibraryTask(manager.LeaveSessionAsync);
        else if (action == PlaceRowAction.Button && retrieves) _placeConfirm = SceneRetrieveId(scene.Id);
        else if (action == PlaceRowAction.Button && share == null && latest != null) _placeConfirm = publishId;
        else if (action == PlaceRowAction.Button) PublishPlaceScene(place, scene, share, overwriteRemote: false);

        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        if (share == null && latest != null && DrawPlaceConfirm(publishId, Loc.Get("Places.Ui.Npc.PublishOver.Confirm", scene.Title, ScenarioTitle(latest)),
                buttonLabel, publishBlocked == null && !manager.IsBusy, CapsuleButtonRole.Warning))
            PublishPlaceScene(place, scene, share, overwriteRemote: false);
        if (conflict && DrawSceneConflict(manager, scene.Id, scene.Title, publishBlocked == null))
            PublishPlaceScene(place, scene, share, overwriteRemote: true);
        if (share != null && session == null && !conflict) DrawSceneRetrieveConfirm(manager, scene.Id, scene.Title);
        if (share != null && (session != null || place is { EditorsCanEditNpcs: true, AllowedEditors.Count: > 0 } || manager.CanEditTogether(share.Id))) DrawNpcSession(manager, share.Id, blocked);
        if (DrawPlaceConfirm(confirmId, Loc.Get(share == null ? "Places.Ui.Npc.Delete.Confirm" : "Places.Ui.Npc.Delete.ConfirmPublished", scene.Title),
                Loc.Get("Places.Ui.Delete"), !manager.IsBusy))
            _ = DeletePlaceSceneAsync(scene.Id, share?.Id);
        if (share != null) DrawScenarioUnpublishConfirm(share);
    }

    private void DrawPlaceSceneMenu(HousingNpcScenario scene, HousingScenarioEntryDto? share, string? blocked, string confirmId)
    {
        bool idle = !_housingScenarioManager!.IsBusy;
        if (PlaceMenuRow(FontAwesomeIcon.Edit, Loc.Get("Places.Ui.Edit"), "edit", blocked == null, blocked))
            Mediator.Publish(new OpenHousingNpcEditorMessage(scene.Id));
        if (share != null) DrawScenarioShareMenu(share, idle);
        PopupMenu.Divider();
        if (PlaceMenuRow(FontAwesomeIcon.Trash, Loc.Get("Places.Ui.Npc.Delete"), "delete", idle, destructive: true))
            _placeConfirm = confirmId;
    }

    private void DrawScenarioShareMenu(HousingScenarioEntryDto share, bool idle)
    {
        if (PlaceMenuRow(FontAwesomeIcon.EyeSlash, Loc.Get("Places.Ui.Unpublish"), "unpublish", idle))
            _placeConfirm = "unpublish" + share.Id.ToString("N");
    }

    private void DrawScenarioUnpublishConfirm(HousingScenarioEntryDto share)
    {
        var manager = _housingScenarioManager!;
        if (DrawPlaceConfirm("unpublish" + share.Id.ToString("N"), Loc.Get("Places.Ui.Npc.Unpublish.Confirm"), Loc.Get("Places.Ui.Unpublish"), !manager.IsBusy))
            _ = manager.DeleteAsync(share.Id);
    }

    private async Task RetrieveRemoteSceneAsync(PlaceEntryDto place, Guid shareId, bool opensEditor)
    {
        await RunLibraryTask(async () =>
        {
            string? sceneId = await _housingScenarioManager!.RetrieveOwnCopyAsync(shareId, isHidden: !IsPlaceElementShown(place, PlaceElement.Npc)).ConfigureAwait(false);
            if (sceneId != null && opensEditor) Mediator.Publish(new OpenHousingNpcEditorMessage(sceneId));
        }).ConfigureAwait(false);
    }

    private void DrawPlaceRemoteSceneRow(PlaceEntryDto place, HousingScenarioEntryDto share, string? blocked, bool shown, bool divided)
    {
        var manager = _housingScenarioManager!;
        string retrieveId = SceneRetrieveId(share.Id.ToString("N"));
        string state = Loc.Get("Places.Ui.PublishedOn", FormatPlaceDate(share.UpdatedUtc ?? share.CreatedUtc)) + " · " + Loc.Get("Places.Ui.NoCopy");
        if (DescribeAuthor(manager.AuthorOf(share.Id)) is { Length: > 0 } author) state += " · " + author;
        var action = DrawPlaceRow("remote" + share.Id.ToString("N"), new PlaceRow(FontAwesomeIcon.Cloud, ScenarioTitle(share), state)
        {
            Divided = divided,
            Badge = shown ? Loc.Get("Places.Ui.Npc.Seen") : null,
            Tooltip = DescribeShare(place, Loc.Get("Places.Ui.Npc.PublishedElsewhere.Tooltip"), share.AllowedIndividuals, share.AllowedSyncshells),
            Button = Loc.Get("Places.Ui.CoEdit.Retrieve"),
            ButtonDisabled = manager.IsBusy,
            ButtonTooltip = Loc.Get("Places.Ui.Npc.Retrieve.Tooltip"),
            Menu = () => DrawScenarioShareMenu(share, !manager.IsBusy),
        });
        bool isRetrieving = action == PlaceRowAction.Button;
        if (isRetrieving && IsPlaceElementShown(place, PlaceElement.Npc) && manager.TurnedOffByRetrieving(share).Count > 0)
        {
            _placeConfirm = retrieveId;
            isRetrieving = false;
        }
        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        if (string.Equals(_placeConfirm, retrieveId, StringComparison.Ordinal))
        {
            string others = string.Join(", ", manager.TurnedOffByRetrieving(share).Select(s => Loc.Get("Places.Ui.Npc.Quoted", s.Title)));
            string text = others.Length == 0 ? Loc.Get("Places.Ui.Npc.Retrieve.Tooltip") : Loc.Get("Places.Ui.Npc.Retrieve.Confirm", ScenarioTitle(share), others);
            isRetrieving |= DrawPlaceConfirm(retrieveId, text, Loc.Get("Places.Ui.CoEdit.Retrieve"), !manager.IsBusy, CapsuleButtonRole.Normal);
        }
        if (isRetrieving) _ = RetrieveRemoteSceneAsync(place, share.Id, opensEditor: blocked == null);
        DrawScenarioUnpublishConfirm(share);
    }

    private static string ScenarioTitle(HousingScenarioEntryDto share)
        => string.IsNullOrWhiteSpace(share.Description) ? Loc.Get("Places.Ui.Npc.UntitledShare") : share.Description;

    private void PublishPlaceScene(PlaceEntryDto place, HousingNpcScenario scene, HousingScenarioEntryDto? share, bool overwriteRemote)
    {
        var (individuals, syncshells) = PlacePublishAccess(place, share?.AllowedIndividuals, share?.AllowedSyncshells);
        List<string>? editors = share == null ? null : [.. share.AllowedEditors];
        _ = _housingScenarioManager!.PublishAsync(share?.Location ?? CurrentLocationFor(place.Kind), scene, scene.Title, individuals, syncshells,
            allowedEditors: editors, overwriteRemote: overwriteRemote, placeId: place.Id);
    }

    private async Task DeletePlaceSceneAsync(string sceneId, Guid? shareId)
    {
        await RunLibraryTask(async () =>
        {
            var manager = _housingScenarioManager!;
            if (shareId is { } published)
            {
                await manager.DeleteAsync(published).ConfigureAwait(false);
                if (manager.OwnShares.Any(s => s.Id == published)) return;
            }
            await _housingNpcScenarioService!.RemoveSceneAsync(sceneId).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
    }

    private void DrawPlaceMembers(List<string> members, Func<string, string> format)
    {
        foreach (string member in members.ToArray())
        {
            using var memberId = ImRaii.PushId(member);
            var button = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Times);
            var pos = BeginTrailingRow(MathF.Min(StageFieldWidth * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X), button.X, out float limit, ImGui.GetFrameHeight());
            string label = format(member);
            string shown = UiSharedService.TruncateToWidth(label, MathF.Max(60f * ImGuiHelpers.GlobalScale, limit - ImGui.GetCursorPosX()));
            ImGui.TextUnformatted(shown);
            if (shown.Length != label.Length) UiSharedService.AttachToolTip(label);
            ImGui.SameLine();
            ImGui.SetCursorPos(pos);
            if (_uiSharedService.IconButton(FontAwesomeIcon.Times)) members.Remove(member);
            UiSharedService.AttachToolTip(Loc.Get("HousingScenario.Remove"));
        }
    }

    private ElsewhereSnapshot ElsewhereOf(HousingNpcScenarioService service, PlaceEntryDto place)
    {
        long now = Environment.TickCount64;
        if (_elsewhere.PlaceId == place.Id && now - _elsewhere.TakenAt < PlaceSnapshotLifetimeMs) return _elsewhere;

        var key = PlaceKey.From(place);
        var scenes = service.OrphanScenes().Where(s => s is { LinkedShareIsDelegated: false, HouseId: not 0 } && PlaceKey.From(s) != key).ToList();
        var shares = _housingScenarioManager!.OwnShares.Where(s => s.Location.HouseId != 0 && PlaceKey.From(s.Location) != key).ToList();
        int count = scenes.Count + shares.Count(s => !scenes.Exists(m => FindSceneShare([s], m) != null));
        return _elsewhere = new ElsewhereSnapshot(place.Id, scenes, shares, count, now);
    }

    private List<HousingScenarioEntryDto> LooseScenarios(PlaceKind kind)
    {
        long now = Environment.TickCount64;
        if (now - _looseScenariosAt >= PlaceSnapshotLifetimeMs)
        {
            var keys = _placeManager!.Places.Select(p => PlaceKey.From(p)?.Area).ToHashSet();
            _looseScenarios = _housingScenarioManager!.OwnShares.Where(s => s.PlaceId == null && !keys.Contains(PlaceKey.From(s.Location)?.Area)).ToList();
            _looseScenariosAt = now;
        }
        return _looseScenarios.Where(s => KindOf(s.Location) == kind).ToList();
    }

    private List<HousingScenarioEntryDto> DelegatedScenarios(PlaceKind kind)
        => _housingScenarioManager!.DelegatedToMe.Where(s => KindOf(s.Location) == kind).ToList();

    private static PlaceKind KindOf(LocationInfo location) => location.HouseId == 0 ? PlaceKind.Outdoor : PlaceKind.Indoor;

    private static string LooseTitleKey(PlaceKind kind) => kind == PlaceKind.Indoor ? "Places.Ui.Loose" : "Places.Ui.Loose.Outdoor";

    private static string LooseTooltipKey(PlaceKind kind) => kind == PlaceKind.Indoor ? "Places.Ui.Loose.Tooltip" : "Places.Ui.Loose.Outdoor.Tooltip";

    private void DrawPlaceNpcElsewhere(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place)
    {
        var manager = _housingScenarioManager!;
        var service = _housingNpcScenarioService;
        if (service == null) return;
        if (DrawPlaceSettingsHeader(navigation, place, Loc.Get("Places.Ui.Npc.Elsewhere"), Loc.Get("Places.Ui.Npc.Elsewhere.Intro"), PlaceView.Npc, Loc.Get("Places.Ui.Npc"))) return;
        string? blocked = PlaceNpcBlockedReason(place);
        DrawPublicationStatus(manager.PublishAnyway, manager.ClearError, manager.IsBusy, manager.LastError, blocked);

        var elsewhere = ElsewhereOf(service, place);
        var scenes = elsewhere.Scenes;
        if (scenes.Count > 0)
        {
            DrawPlaceGroupTitle(Loc.Get("Places.Ui.Npc.Elsewhere.Scenes"), false, true);
            BeginPlainCard();
            for (int i = 0; i < scenes.Count; i++) DrawElsewhereSceneRow(places, service, place, scenes[i], blocked, i < scenes.Count - 1);
            EndPlainCard();
        }

        var shares = elsewhere.Shares;
        if (shares.Count == 0) return;
        DrawPlaceGroupTitle(Loc.Get("Places.Ui.Npc.Elsewhere.Shares"), false, scenes.Count == 0);
        BeginPlainCard();
        for (int i = 0; i < shares.Count; i++) DrawElsewhereShareRow(places, place, shares[i], blocked, i < shares.Count - 1);
        EndPlainCard();
    }

    private void DrawElsewhereSceneRow(PlaceManager places, HousingNpcScenarioService service, PlaceEntryDto place, HousingNpcScenario scene, string? blocked, bool divided)
    {
        string confirmId = "move" + scene.Id;
        bool? compatible = service.IsLayoutCompatible(scene);
        string origin = PlaceKey.From(scene) is { } key ? places.DescribeKey(key) : Loc.Get("Places.Ui.UnknownAddress");
        var action = DrawPlaceRow(confirmId, new PlaceRow(FontAwesomeIcon.Users, scene.Title, FormatNpcCount(scene.Entries.Count) + " · " + origin)
        {
            Divided = divided,
            Button = Loc.Get("HousingNpc.Editor.OrphanMoveHere"),
            ButtonDisabled = blocked != null,
            ButtonTooltip = blocked ?? compatible switch
            {
                true => Loc.Get("HousingNpc.Editor.OrphanMoveTipSameLayout"),
                false => Loc.Get("Places.Ui.Npc.Move.OtherLayout"),
                null => Loc.Get("Places.Ui.Npc.Move.UnknownLayout"),
            },
        });
        if (action == PlaceRowAction.Button) _placeConfirm = confirmId;
        if (!string.Equals(_placeConfirm, confirmId, StringComparison.Ordinal)) return;

        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        if (DrawPlaceConfirm(confirmId, DescribeSceneMove(places, scene, origin, compatible), Loc.Get("HousingNpc.Editor.OrphanMoveHere"), blocked == null))
            _ = places.MoveSceneHereAsync(scene.Id, place.Id);
    }

    private string DescribeSceneMove(PlaceManager places, HousingNpcScenario scene, string origin, bool? compatible)
    {
        string from = scene.PlaceId is { } placeId && places.Find(placeId) is { } current ? PlaceTitle(current) : origin;
        string text = Loc.Get("Places.Ui.Npc.Move.From", from);
        if (FindSceneShare(_housingScenarioManager!.OwnShares, scene) != null) text += " " + Loc.Get("Places.Ui.Npc.Move.Published");
        if (compatible != true) text += " " + Loc.Get(compatible == false ? "Places.Ui.Npc.Move.OtherLayout" : "Places.Ui.Npc.Move.UnknownLayout");
        return text;
    }

    private void DrawElsewhereShareRow(PlaceManager places, PlaceEntryDto place, HousingScenarioEntryDto share, string? blocked, bool divided)
    {
        var manager = _housingScenarioManager!;
        string confirmId = "republish" + share.Id.ToString("N");
        bool orphan = _housingOwnershipService?.IsLikelyOrphan(share.Location) ?? false;
        string address = PlaceKey.From(share.Location) is { } key ? places.DescribeKey(key) : Loc.Get("Places.Ui.UnknownAddress");
        var action = DrawPlaceRow(confirmId, new PlaceRow(FontAwesomeIcon.Cloud, ScenarioTitle(share), address)
        {
            Divided = divided,
            SubtitleColor = orphan ? ImGuiColors.DalamudYellow : null,
            Tooltip = orphan ? Loc.Get("HousingScenario.OrphanShareTip") : null,
            Button = Loc.Get("HousingScenario.RepublishHere"),
            ButtonDisabled = blocked != null || manager.IsBusy,
            ButtonTooltip = blocked,
            Menu = () =>
            {
                if (PlaceMenuRow(FontAwesomeIcon.EyeSlash, Loc.Get("Places.Ui.Unpublish"), "unpublish", !manager.IsBusy))
                    _placeConfirm = "unpublish" + share.Id.ToString("N");
            },
        });
        if (action == PlaceRowAction.Button) _placeConfirm = confirmId;

        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        if (DrawPlaceConfirm(confirmId, Loc.Get("Places.Ui.Npc.RepublishHere.Confirm"), Loc.Get("HousingScenario.RepublishHere"), blocked == null && !manager.IsBusy))
            _ = RepublishSceneHereAsync(place, share.Id);
        DrawScenarioUnpublishConfirm(share);
    }

    private async Task RepublishSceneHereAsync(PlaceEntryDto place, Guid shareId)
    {
        await RunLibraryTask(async () =>
        {
            var manager = _housingScenarioManager!;
            if (_housingNpcScenarioService?.CurrentLocation is not { } here || PlaceKey.From(here) != PlaceKey.From(place)) return;
            await manager.RepublishAtAsync(shareId, here, placeId: place.Id).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private void DrawScenesSharedWithMe(PlaceNavigation navigation, PlaceKind kind)
    {
        var manager = _housingScenarioManager!;
        if (DrawPlaceBack(Loc.Get(kind == PlaceKind.Indoor ? "CharaDataHub.Nav.Indoor" : "CharaDataHub.Nav.Outdoor")))
        {
            GoToPlaceView(navigation, PlaceView.List);
            return;
        }
        manager.KeepDelegationsFresh();
        var delegated = DelegatedScenarios(kind);
        var decors = DelegatedDecors(kind);
        int entrusted = delegated.Count + decors.Count;
        if (entrusted > 0) DrawPlaceSubheading(Loc.Get("Places.Ui.Shared"), Loc.Get("Places.Ui.Shared.Intro"));
        DrawDecorStatus(manager.LastError, _placeManager!.LastError);

        if (entrusted > 0)
        {
            var editable = manager.GetEditableSharesHere();
            BeginPlainCard();
            for (int i = 0; i < delegated.Count; i++)
            {
                var entry = delegated[i];
                bool here = editable.Any(s => s.Id == entry.Id);
                string leaveId = "leave" + entry.Id.ToString("N");
                string owner = FormatOwner(entry.OwnerUid, entry.OwnerAlias);
                string address = PlaceKey.From(entry.Location) is { } key ? _placeManager.DescribeKey(key) : Loc.Get("Places.Ui.UnknownAddress");
                var session = manager.IsInSession(entry.Id) ? manager.Session : null;
                var (state, needsAttention) = session?.Describe() ?? (address, false);
                string buttonTooltip = here ? "Places.Ui.Visit.Npc.Edit.Tooltip" : "HousingScenario.DelegatedGoThereTip";
                if (session != null) buttonTooltip = "Places.Ui.Session.Npc.Leave.Tooltip";
                var action = DrawPlaceRow(entry.Id.ToString("N"), new PlaceRow(FontAwesomeIcon.Users, ScenarioTitle(entry), owner + " · " + state)
                    {
                        SubtitleColor = needsAttention ? ImGuiColors.DalamudYellow : null,
                        Divided = i < entrusted - 1,
                        Tooltip = Loc.Get("Places.Ui.UpdatedOn", FormatPlaceDate(entry.UpdatedUtc ?? entry.CreatedUtc)),
                        Button = Loc.Get(session != null ? "Places.Ui.Session.Leave" : "Places.Ui.Edit"),
                        ButtonDisabled = (session == null && !here) || manager.IsBusy,
                        ButtonTooltip = Loc.Get(buttonTooltip),
                        Menu = entry.PlaceId == null ? null : () => DrawLeaveEditingMenu(entry.PlaceId, leaveId),
                    });
                if (action == PlaceRowAction.Button && session != null) _ = RunLibraryTask(manager.LeaveSessionAsync);
                else if (action == PlaceRowAction.Button) _ = RunLibraryTask(() => manager.EditSharedSceneAsync(entry.Id));
                using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
                DrawNpcSession(manager, entry.Id, here ? null : Loc.Get("HousingScenario.DelegatedGoThereTip"));
                DrawLeaveEditingConfirm(leaveId, entry.PlaceId, entry.PlaceName);
            }
            for (int i = 0; i < decors.Count; i++) DrawDelegatedDecorRow(decors[i], i < decors.Count - 1);
            EndPlainCard();
        }

        var loose = LooseScenarios(kind);
        if (entrusted + loose.Count == 0) DrawPlaceSubheading(Loc.Get("Places.Ui.Shared"), Loc.Get("Places.Ui.Shared.Empty"));
        if (loose.Count == 0) return;
        DrawPlaceGroupTitle(Loc.Get(LooseTitleKey(kind)), false, entrusted == 0);
        BeginPlainCard();
        for (int i = 0; i < loose.Count; i++)
        {
            var share = loose[i];
            string address = PlaceKey.From(share.Location) is { } key ? _placeManager.DescribeKey(key) : Loc.Get("Places.Ui.UnknownAddress");
            if (DrawPlaceRow("loose" + share.Id.ToString("N"), new PlaceRow(FontAwesomeIcon.Cloud, ScenarioTitle(share), address)
                {
                    Divided = i < loose.Count - 1,
                    Tooltip = Loc.Get(LooseTooltipKey(kind)),
                    Button = Loc.Get("Places.Ui.Unpublish"),
                    ButtonDisabled = manager.IsBusy,
                }) == PlaceRowAction.Button)
                _placeConfirm = "unpublish" + share.Id.ToString("N");
            using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
            DrawScenarioUnpublishConfirm(share);
        }
        EndPlainCard();
        DrawSceneEditors(loose, []);
    }

    private static bool IsTitleUnreadable(string? problem) => string.Equals(problem, PlaceTitleService.UnreadableProblem, StringComparison.Ordinal);

    private void DrawPlaceTitleRow(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place)
    {
        if (_placeTitles == null) return;

        var row = DescribePlaceTitle(places, place, _placeTitles.ProblemOf(PlaceTitleText.WithoutMark(place.Name)));
        BeginPlainCard();
        var action = DrawPlaceRow("title", row with { Openable = true });
        EndPlainCard();
        if (action == PlaceRowAction.Toggle) SetPlaceTitled(places, place, !IsPlaceTitled(place));
        else if (action == PlaceRowAction.Open) GoToPlaceView(navigation, PlaceView.Title);
    }

    private PlaceRow DescribePlaceTitle(PlaceManager places, PlaceEntryDto place, string? problem)
    {
        bool isTitled = IsPlaceTitled(place);
        bool isShown = ShowsSomething(place, SnapshotOf(places, place));
        string name = PlaceTitleText.WithoutMark(place.Name);
        string? tooLong = !isTitled && name.Length > PlaceManager.MaxNameLength ? NameProblem(name, PlaceManager.MaxNameLength) : null;
        string subtitle = isShown ? "Places.Ui.Title.Shown" : "Places.Ui.Title.Nothing";
        if (tooLong != null) subtitle = "Places.Ui.Title.TooLong";
        else if (problem != null) subtitle = problem;
        else if (!isTitled) subtitle = "Places.Ui.Title.Off";

        return new PlaceRow(FontAwesomeIcon.Heading, Loc.Get("Places.Ui.Title"), Loc.Get(subtitle))
        {
            Switch = isTitled,
            SwitchDisabled = tooLong != null,
            SwitchTooltip = tooLong ?? Loc.Get("Places.Ui.Switch.Title"),
            Muted = !isTitled || !isShown || problem != null,
        };
    }

    private bool ShowsSomething(PlaceEntryDto place, PlaceSnapshot snapshot)
        => IsPlaceActive(place) && PlaceElementsOf(place).Any(e => IsPlaceElementOn(place, e) && (e == PlaceElement.Npc ? HasPlacedNpcs(snapshot) : HasContent(snapshot, e)));

    private static bool HasPlacedNpcs(PlaceSnapshot snapshot)
        => snapshot.Scenarios.Count > 0 || snapshot.Scenes.Any(s => s is { Enabled: true, Entries.Count: > 0 });

    private void DrawPlaceTitlePage(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place)
    {
        if (DrawPlaceSettingsHeader(navigation, place, Loc.Get("Places.Ui.Title"), Loc.Get("Places.Ui.Title.Intro")) || _placeTitles is not { } titles) return;
        DrawPlaceErrors(places.LastError);

        var saved = PlaceTitleText.Split(place.Name);
        var title = saved.IsTitled && _placeTitleDraft is { } draft && draft.PlaceId == place.Id ? draft.Title : saved;
        string fullName = title.Join();
        string? problem = fullName.Length == 0 ? null : titles.ProblemOf(PlaceTitleText.WithoutMark(fullName));

        BeginPlainCard();
        var action = DrawPlaceRow("show", DescribePlaceTitle(places, place, problem) with
        {
            Title = Loc.Get("Places.Ui.Title.Show"),
            Button = Loc.Get("Places.Ui.Title.Preview"),
            ButtonDisabled = fullName.Length == 0 || IsTitleUnreadable(problem),
        });
        EndPlainCard();
        if (action == PlaceRowAction.Toggle) SetPlaceTitled(places, place, !IsPlaceTitled(place));
        else if (action == PlaceRowAction.Button) titles.Preview(fullName, PlaceKey.From(place)?.District ?? 0);

        if (saved.IsTitled) DrawPlaceTitleForm(places, navigation, place.Id, saved, title);
    }

    private void DrawPlaceTitleForm(PlaceManager places, PlaceNavigation navigation, Guid placeId, PlaceTitleText saved, PlaceTitleText title)
    {
        UiSharedService.BeginSectionCard(Loc.Get("Places.Ui.Title.Look"), FontAwesomeIcon.PaintBrush);
        float width = PlaceFieldWidth();
        DrawDecorFieldLabel(Loc.Get("Places.Ui.Title.Text"));
        ImGui.SetNextItemWidth(width);
        string name = title.Name;
        bool submitted = ImGui.InputTextWithHint("##name", Loc.Get("Places.Ui.Name.Hint"), ref name, PlaceNameBufferSize, ImGuiInputTextFlags.EnterReturnsTrue);
        UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Title.Text.Help"), ImGuiColors.DalamudGrey);
        title = title with { Name = name };
        submitted |= DrawTitleLook(ref title, width, PlaceNameBufferSize);
        _placeTitleDraft = title == saved ? null : (placeId, title);

        string fullName = title.Join();
        if (!string.Equals(fullName, saved.Join(), StringComparison.Ordinal))
        {
            ImGuiHelpers.ScaledDummy(6f);
            string? problem = NameProblem(PlaceTitleText.WithoutMark(fullName), PlaceManager.MaxNameLength, hasRegionField: true);
            bool canSave = problem == null && !places.IsBusy;
            bool confirmed = DrawHubFormFooter(problem, Loc.Get("Common.Cancel"), Loc.Get("Common.Save"), FontAwesomeIcon.Check, canSave, null, out bool cancelled);
            bool isSaved = (confirmed || submitted) && canSave;
            if (isSaved || cancelled) GoToPlaceView(navigation, PlaceView.Detail);
            if (isSaved) _ = places.SetTitleAsync(placeId, title);
        }
        UiSharedService.EndSectionCard();
    }

    private static bool DrawTitleLook(ref PlaceTitleText title, float width, int nameBufferSize)
    {
        DrawDecorFieldLabel(Loc.Get("Places.Ui.Region"));
        ImGui.SetNextItemWidth(width);
        string region = title.Region;
        bool submitted = ImGui.InputTextWithHint("##titleRegion", Loc.Get("Places.Ui.Region.Hint"), ref region, nameBufferSize, ImGuiInputTextFlags.EnterReturnsTrue);
        UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Region.Help"), ImGuiColors.DalamudGrey, ImGui.GetCursorPosX() + width);

        float sliderWidth = MathF.Min(width, TitleSliderWidth * ImGuiHelpers.GlobalScale);
        DrawDecorFieldLabel(Loc.Get("Places.Ui.Title.Transparency", title.Transparency));
        const int steps = PlaceTitleText.MaxTransparency / PlaceTitleText.TransparencyStep;
        float position = 1f - title.Transparency / (float)PlaceTitleText.MaxTransparency;
        GlassSlider.Draw("##titleTransparency", ref position, sliderWidth, Loc.Get("Places.Ui.Title.Transparency.Tooltip"), steps + 1);
        int transparency = PlaceTitleText.MaxTransparency - (int)MathF.Round(position * steps) * PlaceTitleText.TransparencyStep;

        DrawDecorFieldLabel(Loc.Get("Places.Ui.Title.Duration"));
        ImGui.SetNextItemWidth(sliderWidth);
        int seconds = title.Seconds;
        ThemedSlider.Int("##titleDuration", ref seconds, PlaceTitleText.MinSeconds, PlaceTitleText.MaxSeconds, "%d s");
        UiSharedService.AttachToolTip(Loc.Get("Places.Ui.Title.Duration.Tooltip"));
        title = title with { Region = region, Transparency = transparency, Seconds = seconds };
        return submitted;
    }

    private static string DescribeAudience(PlaceEntryDto place) => place.Audience switch
    {
        PlaceAudience.Everyone => Loc.Get("Places.Ui.Audience.Everyone"),
        PlaceAudience.PairsAndSyncshells => Loc.Get("Places.Ui.Audience.Pairs"),
        PlaceAudience.Chosen => Loc.Get("Places.Ui.Audience.Chosen.Summary", place.AllowedIndividuals.Count, place.AllowedSyncshells.Count),
        _ => Loc.Get("Places.Ui.Audience.AsPublished"),
    };

    private void DrawPlaceAudience(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place)
    {
        if (_placeAudienceDraftFor != place.Id)
        {
            _placeAudienceDraftFor = place.Id;
            _placeAudienceDraft = place.Audience;
            _placeAudienceIndividuals.Clear();
            _placeAudienceSyncshells.Clear();
            if (place.Audience == PlaceAudience.Chosen)
            {
                _placeAudienceIndividuals.AddRange(place.AllowedIndividuals);
                _placeAudienceSyncshells.AddRange(place.AllowedSyncshells);
            }
            else if (place.Audience == PlaceAudience.AsPublished)
            {
                var content = SnapshotOf(places, place);
                foreach (string uid in content.Furniture.SelectMany(s => s.AllowedIndividuals)
                    .Concat(content.Scenarios.SelectMany(s => s.AllowedIndividuals)).Concat(content.Decors.SelectMany(s => s.AllowedIndividuals)))
                    AddUnique(_placeAudienceIndividuals, uid);
                foreach (string gid in content.Furniture.SelectMany(s => s.AllowedSyncshells)
                    .Concat(content.Scenarios.SelectMany(s => s.AllowedSyncshells)).Concat(content.Decors.SelectMany(s => s.AllowedSyncshells)))
                    AddUnique(_placeAudienceSyncshells, gid);
            }
        }

        if (DrawPlaceSettingsHeader(navigation, place, Loc.Get("Places.Ui.Audience"),
                Loc.Get(place.Kind == PlaceKind.Indoor ? "Places.Ui.Audience.Intro.Indoor" : "Places.Ui.Audience.Intro.Outdoor"))) return;
        DrawPlaceErrors(places.LastError);

        bool isPublic = place.Audience == PlaceAudience.Everyone;
        BeginPlainCard();
        if (place.Audience == PlaceAudience.AsPublished)
            DrawPlaceAudienceRow(PlaceAudience.AsPublished, FontAwesomeIcon.History, "Places.Ui.Audience.AsPublished", "Places.Ui.Audience.AsPublished.Subtitle", true);
        DrawPlaceAudienceRow(PlaceAudience.PairsAndSyncshells, FontAwesomeIcon.UserFriends, "Places.Ui.Audience.Pairs", "Places.Ui.Audience.Pairs.Subtitle", true);
        DrawPlaceAudienceRow(PlaceAudience.Chosen, FontAwesomeIcon.UserCheck, "Places.Ui.Audience.Chosen", "Places.Ui.Audience.Chosen.Subtitle", isPublic);
        if (isPublic)
            DrawPlaceAudienceRow(PlaceAudience.Everyone, FontAwesomeIcon.Globe, "Places.Ui.Audience.Everyone", "Places.Ui.Audience.Everyone.Subtitle", false);
        EndPlainCard();

        bool chosen = _placeAudienceDraft == PlaceAudience.Chosen;
        if (chosen)
        {
            UiSharedService.BeginSectionCard(Loc.Get("Places.Ui.Audience.Chosen"), FontAwesomeIcon.UserCheck);
            DrawDecorFieldLabel(Loc.Get("Stages.Access.Pairs"));
            DrawPairPicker("placePairs", string.Empty, _placeAudienceIndividuals, uid => AddUnique(_placeAudienceIndividuals, uid));
            DrawPlaceMembers(_placeAudienceIndividuals, FormatPairLabel);
            ImGuiHelpers.ScaledDummy(4f);
            DrawDecorFieldLabel(Loc.Get("Stages.Access.Syncshells"));
            DrawSyncshellPicker("placeShells", _placeAudienceSyncshells);
            DrawPlaceMembers(_placeAudienceSyncshells, FormatSyncshellLabel);
            UiSharedService.EndSectionCard();
        }

        bool changed = _placeAudienceDraft != place.Audience
            || (chosen && (!SameMembers(_placeAudienceIndividuals, place.AllowedIndividuals) || !SameMembers(_placeAudienceSyncshells, place.AllowedSyncshells)));
        if (!changed) return;
        bool complete = !chosen || _placeAudienceIndividuals.Count + _placeAudienceSyncshells.Count > 0;
        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        if (DrawHubFormFooter(complete ? null : Loc.Get("Places.Ui.Audience.Chosen.Empty"), Loc.Get("Common.Cancel"), Loc.Get("Common.Save"), FontAwesomeIcon.Check,
                complete && !places.IsBusy, null, out bool cancelled))
        {
            GoToPlaceView(navigation, PlaceView.Detail);
            _ = places.SetAudienceAsync(place.Id, _placeAudienceDraft, _placeAudienceIndividuals.ToArray(), _placeAudienceSyncshells.ToArray());
        }
        if (cancelled) GoToPlaceView(navigation, PlaceView.Detail);
    }

    private void DrawPlaceAudienceRow(PlaceAudience audience, FontAwesomeIcon icon, string titleKey, string subtitleKey, bool divided)
    {
        bool selected = _placeAudienceDraft == audience;
        if (DrawPlaceRow(audience.ToString(), new PlaceRow(icon, Loc.Get(titleKey), Loc.Get(subtitleKey))
            { Openable = true, Checked = selected, HideChevron = true, Muted = !selected, Divided = divided }) == PlaceRowAction.Open)
            _placeAudienceDraft = audience;
    }

    private static bool SameMembers(List<string> left, List<string> right)
        => left.Count == right.Count && left.TrueForAll(l => right.Contains(l, StringComparer.OrdinalIgnoreCase));

    private static string DescribeDecors(PlaceSnapshot snapshot)
        => snapshot.Decors.Count == 0 ? Loc.Get("Places.Ui.Nothing") : string.Join(", ", snapshot.Decors.Select(DecorTitle));

    private static string DecorTitle(StageShareEntryDto entry) => string.IsNullOrWhiteSpace(entry.StageName) ? Loc.Get("Places.Ui.Decor.Untitled") : entry.StageName;

    private void DrawPlaceDecors(PlaceNavigation navigation, PlaceEntryDto place, PlaceKey? here)
    {
        var manager = _stageShareManager!;
        var snapshot = SnapshotOf(_placeManager!, place);
        if (DrawPlaceSettingsHeader(navigation, place, Loc.Get("Places.Ui.Decor"), Loc.Get("Places.Ui.Decor.Intro"))) return;
        DrawDecorStatus();
        var choice = manager.OwnChoice;
        bool isInStagehand = snapshot.Decors.Any(d => choice.InStagehand.Contains(d.Id));
        if (isInStagehand || snapshot.Decors.Any(d => choice.BehindEditor.Contains(d.Id)))
        {
            UiSharedService.DrawNotice(Loc.Get(isInStagehand ? "Places.Ui.Decor.ShownByStagehand" : "Places.Ui.Decor.BehindEditor"), UiSharedService.AccentColor, FontAwesomeIcon.InfoCircle);
            ImGuiHelpers.ScaledDummy(4f);
        }

        if (snapshot.Decors.Count > 0)
        {
            _ = LocalStages();
            BeginPlainCard();
            for (int i = 0; i < snapshot.Decors.Count; i++) DrawPlaceDecorRow(manager, place, snapshot.Decors[i], i < snapshot.Decors.Count - 1);
            EndPlainCard();
        }

        string? missing = MissingPluginFor(PlaceElement.Decor);
        if (_placeDecorAddOpen && missing == null)
        {
            DrawPlaceDecorAdd(manager, place);
        }
        else
        {
            string? blocked = missing ?? (IsAtPlaceForDecor(place, here) ? DecorNotOwnerReason(place) : DecorNotHereReason(place, here));
            using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
            if (blocked != null) UiSharedService.ColorTextWrapped(blocked, ImGuiColors.DalamudGrey);
            using (ImRaii.Disabled(blocked != null))
            {
                if (CapsuleButton.Draw(Loc.Get("Places.Ui.Decor.Add"), FontAwesomeIcon.Plus) && blocked == null) _placeDecorAddOpen = true;
            }
        }

        ImGuiHelpers.ScaledDummy(8f);
        DrawStagehandOptionsRow(navigation);
    }

    private bool IsAtPlaceForDecor(PlaceEntryDto place, PlaceKey? here)
        => here != null && PlaceKey.From(place) == here && CurrentStageLocation() is { } location && PlaceKey.From(location) == here;

    private string? DecorNotOwnerReason(PlaceEntryDto place)
        => place.Kind != PlaceKind.Indoor || _dalamudUtilService.OwnsCurrentHouse() ? null : Loc.Get("Places.Ui.Decor.NotOwner");

    private static string DecorNotHereReason(PlaceEntryDto place, PlaceKey? here)
    {
        var key = PlaceKey.From(place);
        if (place.Kind == PlaceKind.Indoor || key == here || !IsSameArea(key, here)) return Loc.Get("Places.Ui.Decor.NotHere");
        return Loc.Get(key is { OutdoorPlot: > 0 } ? "Places.Ui.Decor.NotInGarden" : "Places.Ui.Decor.NotInStreet");
    }

    private LocalStageDefinition[] LocalStages() => PollLocalStages(_stageShareManager!);

    private void DrawPlaceDecorRow(StageShareManager manager, PlaceEntryDto place, StageShareEntryDto entry, bool divided)
    {
        string id = entry.Id.ToString("N");
        string confirmId = "decor" + id;
        string restoreId = "restore" + id;
        string? missing = MissingPluginFor(PlaceElement.Decor);
        LocalStageDefinition? source = FindLocalStage(manager, manager.GetSourceFile(entry.Id));
        bool pending = source != null && manager.IsRepublishPending(entry.Id);
        string subtitle = pending
            ? Loc.Get("Places.Ui.Decor.Pending")
            : Loc.Get("Places.Ui.PublishedOn", FormatPlaceDate(entry.UpdatedUtc ?? entry.CreatedUtc));
        string editor = string.Equals(entry.LastEditorUid, _apiController.UID, StringComparison.Ordinal) ? string.Empty : FormatPairLabel(entry.LastEditorUid);
        bool foreign = manager.IsReplacedOnline(entry);
        bool noCopy = source == null && !foreign && missing == null && HasReadLocalStages;
        if (noCopy) subtitle += " · " + Loc.Get("Places.Ui.NoCopy");
        if (foreign) subtitle = editor.Length == 0 ? Loc.Get("Places.Ui.CoEdit.Copy.Outdated") : Loc.Get("Places.Ui.CoEdit.EditedBy", editor, FormatPlaceDate(entry.UpdatedUtc ?? entry.CreatedUtc));
        string author = DescribeAuthor(manager.AuthorOf(entry.Id));
        if (author.Length > 0) subtitle += " · " + author;
        int npcs = CountDecorNpcs(entry);
        if (npcs > 0) subtitle = FormatNpcCount(npcs) + " · " + subtitle;
        string buttonTooltip = source == null ? Loc.Get("Places.Ui.Decor.NoSource") : Loc.Get(pending ? "Stages.EditedLocally" : "Stages.Republish.Tooltip");
        if (foreign || noCopy) buttonTooltip = noCopy || editor.Length == 0 ? Loc.Get("Places.Ui.CoEdit.Retrieve.Tooltip") : Loc.Get("Places.Ui.CoEdit.RetrieveVersion.Tooltip", editor);
        var session = manager.Session is { } current && current.ShareId == entry.Id ? current : null;
        bool needsAttention = pending || foreign;
        if (session != null) (subtitle, needsAttention) = DescribeSession(manager, session, manager.GetWorkingCopy(entry.Id)?.Path);

        var action = DrawPlaceRow(id, new PlaceRow(FontAwesomeIcon.Cubes, DecorTitle(entry), subtitle)
        {
            Divided = divided,
            Tooltip = DescribeShare(place, string.Join('\n', new[] { entry.Description, author }.Where(l => !string.IsNullOrWhiteSpace(l))), entry.AllowedIndividuals, entry.AllowedSyncshells),
            SubtitleColor = needsAttention ? ImGuiColors.DalamudYellow : null,
            Button = session != null ? Loc.Get("Places.Ui.Session.Leave") : DecorButtonLabel(foreign, noCopy),
            ButtonRole = session == null && pending && !foreign ? CapsuleButtonRole.Warning : CapsuleButtonRole.Normal,
            ButtonDisabled = (session == null && (foreign ? missing != null : source == null && !noCopy)) || manager.IsBusy,
            ButtonTooltip = session != null ? Loc.Get("Places.Ui.Session.Leave.Tooltip") : missing ?? buttonTooltip,
            Menu = () =>
            {
                if (session == null && foreign && source is { } local && PlaceMenuRow(FontAwesomeIcon.Upload, Loc.Get("Places.Ui.Update"), "update", !manager.IsBusy))
                    RepublishPlaceDecor(manager, place, entry, local, allowNpcLoss: false);
                if (session == null && !foreign && source != null && missing == null && PlaceMenuRow(FontAwesomeIcon.Download, Loc.Get("Places.Ui.CoEdit.RetrieveOnline"), "retrieve", !manager.IsBusy))
                    _placeConfirm = restoreId;
                DrawPlaceDecorMenu(manager, entry, confirmId);
            },
        });
        if (action == PlaceRowAction.Button && session != null) _ = manager.LeaveSessionAsync();
        else if (action == PlaceRowAction.Button && (foreign || noCopy)) _ = manager.RetrieveAsync(entry.Id);
        else if (action == PlaceRowAction.Button && source is { } stage) RepublishPlaceDecor(manager, place, entry, stage, allowNpcLoss: false);

        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        using var pushId = ImRaii.PushId(confirmId);
        if (session != null || place is { EditorsCanEditDecors: true, AllowedEditors.Count: > 0 }) DrawDecorSession(manager, entry.Id, session, missing == null && !manager.IsBusy, AwayFrom(entry));
        string conflict = Loc.Get(manager.HasKnownVersion(entry.Id) ? "Places.Ui.CoEdit.Conflict" : "Places.Ui.CoEdit.Conflict.Unknown");
        if (editor.Length > 0) conflict = Loc.Get("Places.Ui.CoEdit.Conflict.By", editor);
        if (session == null && DrawDecorEditPrompts(manager, entry, conflict, missing == null && !manager.IsBusy, source != null) && source is { } forced)
        {
            _decorOverwrite = (entry.Id, entry.ContentRevision);
            RepublishPlaceDecor(manager, place, entry, forced, allowNpcLoss: false, overwrite: true);
        }
        if (session == null) DrawPlaceNpcLoss(manager, place, entry, source);
        if (session == null && !foreign && source != null && DrawPlaceConfirm(restoreId, Loc.Get("Places.Ui.CoEdit.Decor.Retrieve.Confirm", DecorTitle(entry)), Loc.Get("Places.Ui.CoEdit.Retrieve"),
                missing == null && !manager.IsBusy, CapsuleButtonRole.Normal))
            _ = manager.RestoreOnlineAsync(entry.Id);
        if (_placeDecorDescriptionId == entry.Id) DrawPlaceDecorDescription(manager, entry);
        if (DrawPlaceConfirm(confirmId, Loc.Get("Places.Ui.Decor.Unpublish.Confirm"), Loc.Get("Places.Ui.Unpublish"), !manager.IsBusy))
            _ = manager.DeleteAsync(entry.Id);
    }

    private static string DecorButtonLabel(bool foreign, bool noCopy)
    {
        if (foreign) return Loc.Get("Places.Ui.CoEdit.RetrieveVersion");
        return Loc.Get(noCopy ? "Places.Ui.CoEdit.Retrieve" : "Places.Ui.Update");
    }

    private void DrawPlaceNpcLoss(StageShareManager manager, PlaceEntryDto place, StageShareEntryDto entry, LocalStageDefinition? source)
    {
        if (!manager.IsNpcLossPending(entry.Id)) return;
        if (DrawNpcLossPrompt(DecorTitle(entry), source != null && !manager.IsBusy, out bool cancelled) && source is { } confirmed)
            RepublishPlaceDecor(manager, place, entry, confirmed, allowNpcLoss: true, overwrite: _decorOverwrite == (entry.Id, entry.ContentRevision));
        if (cancelled) manager.DismissNpcLoss(entry.Id);
    }

    private void DrawPlaceDecorMenu(StageShareManager manager, StageShareEntryDto entry, string confirmId)
    {
        bool idle = !manager.IsBusy;
        if (PlaceMenuRow(FontAwesomeIcon.Edit, Loc.Get("Places.Ui.Decor.EditDescription"), "description", idle))
        {
            _placeDecorDescriptionId = entry.Id;
            _placeDecorDescriptionEdit = entry.Description;
        }
        if (CountDecorNpcs(entry) > 0 && manager.GetSourceFile(entry.Id) is { } source
            && PlaceMenuRow(FontAwesomeIcon.Users, Loc.Get("Places.Ui.Decor.EditNpcs"), "npcs", manager.IsStagehandAvailable && !manager.IsInSession(entry.Id), manager.IsInSession(entry.Id) ? Loc.Get("Places.Ui.Session.NoNpcs") : null))
            Mediator.Publish(new OpenDecorNpcEditorMessage(source, DecorTitle(entry)));
        PopupMenu.Divider();
        if (PlaceMenuRow(FontAwesomeIcon.Trash, Loc.Get("Places.Ui.Unpublish"), "delete", idle, destructive: true))
            _placeConfirm = confirmId;
    }

    private void DrawPlaceDecorDescription(StageShareManager manager, StageShareEntryDto entry)
    {
        ImGui.SetNextItemWidth(PlaceFieldWidth());
        ImGui.InputTextWithHint("##description", Loc.Get("Stages.Description.Hint"), ref _placeDecorDescriptionEdit, StageShareManager.MaxDescriptionLength);
        if (DrawHubFormFooter(null, Loc.Get("Common.Cancel"), Loc.Get("Common.Save"), FontAwesomeIcon.Check, !manager.IsBusy, null, out bool cancelled))
        {
            _ = manager.UpdateVisibilityAsync(entry.Id, _placeDecorDescriptionEdit, [.. entry.AllowedIndividuals], [.. entry.AllowedSyncshells]);
            _placeDecorDescriptionId = Guid.Empty;
        }
        if (cancelled) _placeDecorDescriptionId = Guid.Empty;
    }

    private void RepublishPlaceDecor(StageShareManager manager, PlaceEntryDto place, StageShareEntryDto entry, LocalStageDefinition source, bool allowNpcLoss, bool overwrite = false)
    {
        var (individuals, syncshells) = PlacePublishAccess(place, entry.AllowedIndividuals, entry.AllowedSyncshells);
        _ = manager.PublishAsync(source, entry.Location, entry.Description, individuals, syncshells,
            existingShareId: entry.Id, allowNpcLoss: allowNpcLoss, placeId: place.Id, overwrite: overwrite);
    }

    private void DrawPlaceDecorAdd(StageShareManager manager, PlaceEntryDto place)
    {
        UiSharedService.BeginSectionCard(Loc.Get("Places.Ui.Decor.Add"), FontAwesomeIcon.Plus);
        using var pushId = ImRaii.PushId("placeDecorAdd");
        var localStages = LocalStages();
        var location = CurrentStageLocation();
        bool here = location is { } current && PlaceKey.From(current) == PlaceKey.From(place);
        int selected = Array.FindIndex(localStages, s => string.Equals(s.Filename, _placeDecorFilename, StringComparison.Ordinal));
        float fieldWidth = PlaceFieldWidth();
        bool missing = false;

        if (localStages.Length == 0)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Stages.NoLocalStage"), ImGuiColors.DalamudGrey);
            UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Decor.FolderPointer"), ImGuiColors.DalamudGrey);
        }
        else
        {
            DrawDecorFieldLabel(Loc.Get("Stages.LocalStage"));
            ImGui.SetNextItemWidth(fieldWidth);
            using (var combo = UiSharedService.Combo("##stage", selected >= 0 ? StageLabel(localStages[selected]) : Loc.Get("Stages.SelectStage")))
            {
                if (combo)
                {
                    for (int i = 0; i < localStages.Length; i++)
                    {
                        using var id = ImRaii.PushId(i);
                        if (ImGui.Selectable(StageLabel(localStages[i]), i == selected)) _placeDecorFilename = localStages[i].Filename;
                    }
                }
            }

            if (selected >= 0)
            {
                var (path, exists) = LocalStagePathOf(localStages[selected]);
                missing = !exists;
                if (missing)
                {
                    UiSharedService.ColorTextWrapped(Loc.Get("Stages.Error.FileNotFound"), ImGuiColors.DalamudRed);
                    UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Decor.FolderPointer"), ImGuiColors.DalamudGrey);
                }
                else
                {
                    DrawDecorNpcCount(path, fieldWidth);
                }
            }

            ImGuiHelpers.ScaledDummy(4f);
            DrawDecorFieldLabel(Loc.Get("Stages.Description"));
            ImGui.SetNextItemWidth(fieldWidth);
            ImGui.InputTextWithHint("##description", Loc.Get("Stages.Description.Hint"), ref _placeDecorDescription, StageShareManager.MaxDescriptionLength);
        }

        ImGuiHelpers.ScaledDummy(6f);
        string? blocked = null;
        if (localStages.Length > 0 && selected < 0) blocked = Loc.Get("DecorCatalog.Publish.Blocked.SelectStage");
        else if (missing) blocked = Loc.Get("DecorCatalog.Publish.Blocked.FileMissing");
        else if (!here) blocked = DecorNotHereReason(place, location is { } elsewhere ? PlaceKey.From(elsewhere) : null);
        else blocked = DecorNotOwnerReason(place);
        if (DrawHubFormFooter(blocked, Loc.Get("Common.Cancel"), Loc.Get("Places.Ui.Publish"), FontAwesomeIcon.Upload,
                blocked == null && selected >= 0 && !manager.IsBusy, null, out bool cancelled))
        {
            var (individuals, syncshells) = PlacePublishAccess(place, null, null);
            _ = manager.PublishAsync(localStages[selected], location!.Value, _placeDecorDescription, individuals, syncshells, placeId: place.Id);
            cancelled = true;
        }
        if (cancelled)
        {
            _placeDecorAddOpen = false;
            _placeDecorDescription = string.Empty;
            _placeDecorFilename = string.Empty;
        }
        UiSharedService.EndSectionCard();
    }

    private void DrawStagehandOptionsView(PlaceNavigation navigation)
    {
        var place = navigation.OptionsOrigin == PlaceView.Decor ? _placeManager!.Find(navigation.PlaceId) : null;
        string back = place != null ? Loc.Get("Places.Ui.Decor") : Loc.Get(_hubPage == HubPage.Indoor ? "CharaDataHub.Nav.Indoor" : "CharaDataHub.Nav.Outdoor");
        if (DrawPlaceBack(back))
        {
            GoToPlaceView(navigation, place != null ? PlaceView.Decor : PlaceView.List);
            return;
        }
        DrawPlaceSubheading(Loc.Get("Places.Ui.StagehandOptions"), null);
        string? missing = MissingPluginFor(PlaceElement.Decor);
        if (missing != null) DrawStagehandMissing(_stageShareManager!, missing);
        DrawStageOptions(missing == null);
        UiSharedService.EndSectionCard();
    }

    private static string ArrivalModeKey(ArrivalOfferMode mode) => mode switch
    {
        ArrivalOfferMode.Automatic => "Arrival.Mode.Automatic",
        ArrivalOfferMode.Never => "Arrival.Mode.Never",
        _ => "Arrival.Mode.Ask",
    };

    private void DrawArrivalOptionsView(PlaceNavigation navigation)
    {
        if (DrawPlaceBack(Loc.Get(_hubPage == HubPage.Indoor ? "CharaDataHub.Nav.Indoor" : "CharaDataHub.Nav.Outdoor")))
        {
            GoToPlaceView(navigation, PlaceView.List);
            return;
        }
        DrawPlaceSubheading(Loc.Get("Arrival.Options"), Loc.Get("Arrival.Options.Help"));

        var configuration = _mareConfigService.Current;
        UiSharedService.BeginSectionCard(Loc.Get("Arrival.Trusted"), FontAwesomeIcon.UserFriends);
        ImGui.SetNextItemWidth(PlaceFieldWidth());
        using (var combo = UiSharedService.Combo("##arrivalMode", Loc.Get(ArrivalModeKey(configuration.ArrivalOfferMode))))
        {
            if (combo)
            {
                foreach (var mode in Enum.GetValues<ArrivalOfferMode>())
                {
                    if (!ImGui.Selectable(Loc.Get(ArrivalModeKey(mode)), mode == configuration.ArrivalOfferMode) || mode == configuration.ArrivalOfferMode) continue;
                    configuration.ArrivalOfferMode = mode;
                    SaveArrivalOptions();
                }
            }
        }

        UiSharedService.BeginSectionCard(Loc.Get("Arrival.Others"), FontAwesomeIcon.Globe);
        bool fromOthers = configuration.ArrivalOffersFromOthers;
        if (ToggleSwitch.Draw(Loc.Get("Arrival.Others.Places"), ref fromOthers))
        {
            configuration.ArrivalOffersFromOthers = fromOthers;
            SaveArrivalOptions();
        }
        UiSharedService.ColorTextWrapped(Loc.Get("Arrival.Others.Help"), ImGuiColors.DalamudGrey);

        UiSharedService.BeginSectionCard(Loc.Get("Arrival.PlaceTitle"), FontAwesomeIcon.Heading);
        bool showTitles = configuration.ShowPlaceTitles;
        if (ToggleSwitch.Draw(Loc.Get("Arrival.PlaceTitle.Show"), ref showTitles))
        {
            configuration.ShowPlaceTitles = showTitles;
            _mareConfigService.Save();
        }
        UiSharedService.ColorTextWrapped(Loc.Get("Arrival.PlaceTitle.Help"), ImGuiColors.DalamudGrey);
        UiSharedService.EndSectionCard();
    }

    private void SaveArrivalOptions()
    {
        _mareConfigService.Save();
        _arrivalOffers?.ApplyOptions();
    }
}
