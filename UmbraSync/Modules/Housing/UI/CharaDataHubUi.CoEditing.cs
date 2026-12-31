using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private enum ConflictChoice
    {
        None,
        Cancel,
        Retrieve,
        Force,
    }

    private Guid _placeEditorsDraftFor;
    private readonly List<string> _placeEditors = [];
    private List<string> _placeEditorsKnown = [];
    private bool _placeEditorsNpcs;
    private bool _placeEditorsDecors;
    private readonly HashSet<Guid> _decorSendAccepted = [];
    private (Guid ShareId, int? Revision)? _decorOverwrite;

    private List<HousingScenarioEntryDto> ScenesWithEditors(PlaceEntryDto place)
    {
        var area = PlaceKey.From(place)?.Area;
        return _housingScenarioManager!.OwnShares
            .Where(s => s.AllowedEditors.Count > 0 && (s.PlaceId == place.Id || (s.PlaceId == null && area != null && PlaceKey.From(s.Location)?.Area == area)))
            .ToList();
    }

    private void DrawPlaceCoEditingRow(PlaceNavigation navigation, PlaceEntryDto place)
    {
        bool supported = place.AllowedEditors != null;
        int count = (place.AllowedEditors ?? []).Concat(ScenesWithEditors(place).SelectMany(s => s.AllowedEditors)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        string people = count == 0 ? Loc.Get("Places.Ui.CoEdit.Nobody") : FormatCount("Places.Ui.CoEdit.People", count);
        if (DrawPlaceRow("coEditing", new PlaceRow(FontAwesomeIcon.UserEdit, Loc.Get("Places.Ui.CoEdit"), supported ? people : Loc.Get("Places.Error.CoEditingUnsupported"))
            {
                Openable = supported || count > 0,
                Unavailable = !supported,
                Detail = !supported && count > 0 ? people : string.Empty,
            }) == PlaceRowAction.Open)
            GoToPlaceView(navigation, PlaceView.CoEditing);
    }

    private void DrawPlaceCoEditing(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place)
    {
        if (_placeEditorsDraftFor != place.Id)
        {
            _placeEditorsDraftFor = place.Id;
            _placeEditors.Clear();
            _placeEditors.AddRange(place.AllowedEditors ?? []);
            _placeEditorsKnown = [.. _placeEditors];
            _placeEditorsNpcs = place.EditorsCanEditNpcs || _placeEditors.Count == 0;
            _placeEditorsDecors = place.EditorsCanEditDecors || _placeEditors.Count == 0;
        }
        else if (place.AllowedEditors is { } online && !SameMembers(online, _placeEditorsKnown))
        {
            var merged = PlaceImportPolicy.MergeEditors(online, _placeEditorsKnown, _placeEditors);
            _placeEditors.Clear();
            _placeEditors.AddRange(merged);
            _placeEditorsKnown = [.. online];
        }

        if (DrawPlaceSettingsHeader(navigation, place, Loc.Get("Places.Ui.CoEdit"),
                Loc.Get(place.Kind == PlaceKind.Indoor ? "Places.Ui.CoEdit.Intro.Indoor" : "Places.Ui.CoEdit.Intro.Outdoor"))) return;
        DrawPlaceErrors(places.LastError, _housingScenarioManager!.LastError);

        if (place.AllowedEditors is { } saved) DrawPlaceEditorsForm(places, navigation, place, saved);
        else UiSharedService.DrawNotice(Loc.Get("Places.Error.CoEditingUnsupported"), ImGuiColors.DalamudGrey, FontAwesomeIcon.InfoCircle);

        DrawSceneEditors(ScenesWithEditors(place), _placeEditorsNpcs ? _placeEditors : []);
    }

    private void DrawPlaceEditorsForm(PlaceManager places, PlaceNavigation navigation, PlaceEntryDto place, List<string> saved)
    {
        UiSharedService.BeginSectionCard(Loc.Get("Places.Ui.CoEdit.Who"), FontAwesomeIcon.UserEdit);
        UiSharedService.DrawNotice(Loc.Get("Places.Ui.CoEdit.CopyWarning"), ImGuiColors.DalamudYellow);
        ImGuiHelpers.ScaledDummy(4f);
        DrawPairPicker("placeEditors", string.Empty, _placeEditors, uid => AddUnique(_placeEditors, uid));
        if (_placeEditors.Count == 0) UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.CoEdit.Nobody"), ImGuiColors.DalamudGrey);
        DrawPlaceMembers(_placeEditors, FormatPairLabel);

        BeginPlainCard();
        if (DrawPlaceRow("npcs", new PlaceRow(PlaceElementIcon(PlaceElement.Npc), PlaceElementTitle(PlaceElement.Npc), Loc.Get("Places.Ui.CoEdit.Npc.Subtitle"))
            { Switch = _placeEditorsNpcs, Muted = !_placeEditorsNpcs, Divided = true }) == PlaceRowAction.Toggle)
            _placeEditorsNpcs = !_placeEditorsNpcs;
        if (DrawPlaceRow("decors", new PlaceRow(PlaceElementIcon(PlaceElement.Decor), PlaceElementTitle(PlaceElement.Decor), Loc.Get("Places.Ui.CoEdit.Decor.Subtitle"))
            { Switch = _placeEditorsDecors, Muted = !_placeEditorsDecors }) == PlaceRowAction.Toggle)
            _placeEditorsDecors = !_placeEditorsDecors;
        EndPlainCard();

        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.CoEdit.Reserved"), ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(4f);

        bool changed = !SameMembers(_placeEditors, saved)
            || (saved.Count > 0 && (_placeEditorsNpcs != place.EditorsCanEditNpcs || _placeEditorsDecors != place.EditorsCanEditDecors));
        if (!changed) return;
        bool complete = _placeEditors.Count == 0 || _placeEditorsNpcs || _placeEditorsDecors;
        bool confirmed = DrawHubFormFooter(complete ? null : Loc.Get("Places.Ui.CoEdit.NothingAllowed"), Loc.Get("Common.Cancel"), Loc.Get("Common.Save"),
            FontAwesomeIcon.Check, complete && !places.IsBusy, null, out bool cancelled);
        if (confirmed || cancelled) GoToPlaceView(navigation, PlaceView.Detail);
        if (confirmed) _ = places.SetEditorsAsync(place.Id, _placeEditorsKnown.ToArray(), _placeEditors.ToArray(), _placeEditorsNpcs, _placeEditorsDecors);
    }

    private void DrawSceneEditors(IEnumerable<HousingScenarioEntryDto> shares, List<string> covered)
    {
        var manager = _housingScenarioManager!;
        var accesses = shares.SelectMany(s => s.AllowedEditors.Select(uid => (Share: s, Uid: uid)))
            .Where(a => !covered.Contains(a.Uid, StringComparer.OrdinalIgnoreCase)).ToList();
        if (accesses.Count == 0) return;

        DrawPlaceGroupTitle(Loc.Get("Places.Ui.CoEdit.SceneOnly"), false, false);
        BeginPlainCard();
        for (int i = 0; i < accesses.Count; i++)
        {
            var (share, uid) = accesses[i];
            string id = "sceneEditor" + share.Id.ToString("N") + uid;
            string name = FormatPairLabel(uid);
            if (DrawPlaceRow(id, new PlaceRow(FontAwesomeIcon.UserEdit, name, ScenarioTitle(share))
                {
                    Divided = i < accesses.Count - 1,
                    Button = Loc.Get("HousingScenario.Remove"),
                    ButtonDisabled = manager.IsBusy,
                }) == PlaceRowAction.Button)
                _placeConfirm = id;
            using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
            if (DrawPlaceConfirm(id, Loc.Get("Places.Ui.CoEdit.SceneOnly.Confirm", name, ScenarioTitle(share)), Loc.Get("HousingScenario.Remove"), !manager.IsBusy))
                _ = manager.RemoveEditorAsync(share.Id, uid);
        }
        EndPlainCard();
    }

    private List<StageShareEntryDto> DelegatedDecors(PlaceKind kind)
        => _stageShareManager!.DelegatedToMe.Where(s => (PlaceKey.IsIndoor(s.Location) ? PlaceKind.Indoor : PlaceKind.Outdoor) == kind).ToList();

    private string FormatOwner(string uid, string alias)
    {
        string label = FormatPairLabel(uid);
        return string.Equals(label, uid, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(alias) ? alias : label;
    }

    private void DrawDelegatedDecorRow(StageShareEntryDto entry, bool divided)
    {
        var manager = _stageShareManager!;
        string id = entry.Id.ToString("N");
        string sendId = "send" + id;
        string leaveId = "leave" + id;
        string owner = FormatOwner(entry.OwnerUid, entry.OwnerAlias);
        string address = PlaceKey.From(entry.Location) is { } key ? _placeManager!.DescribeKey(key) : Loc.Get("Places.Ui.UnknownAddress");
        var copy = manager.GetWorkingCopy(entry.Id) is { IsDelegated: true } link ? link : null;
        bool newer = copy != null && manager.IsOnlineNewer(entry);
        bool edited = copy != null && manager.IsRepublishPending(entry.Id);
        bool canSend = copy != null && !newer;
        string? missing = MissingPluginFor(PlaceElement.Decor);
        bool idle = missing == null && !manager.IsBusy;
        string? away = AwayFrom(entry);
        string state = Loc.Get("Places.Ui.CoEdit.Copy.None");
        if (newer) state = Loc.Get("Places.Ui.CoEdit.Copy.Outdated");
        else if (edited) state = Loc.Get("Places.Ui.CoEdit.Copy.Edited");
        else if (copy != null) state = Loc.Get("Places.Ui.CoEdit.Copy.Ready", Path.GetFileNameWithoutExtension(copy.Path));
        var session = manager.Session is { } current && current.ShareId == entry.Id ? current : null;
        bool needsAttention = newer || edited;
        if (session != null) (state, needsAttention) = DescribeSession(manager, session, manager.GetWorkingCopy(entry.Id)?.Path);

        var action = DrawPlaceRow("decor" + id, new PlaceRow(FontAwesomeIcon.Cubes, DecorTitle(entry), missing ?? state)
        {
            Divided = divided,
            Unavailable = missing != null,
            SubtitleColor = missing == null && needsAttention ? ImGuiColors.DalamudYellow : null,
            Detail = owner + " · " + address,
            Tooltip = Loc.Get("Places.Ui.UpdatedOn", FormatPlaceDate(entry.UpdatedUtc ?? entry.CreatedUtc)),
            Button = session != null ? Loc.Get("Places.Ui.Session.Leave") : Loc.Get(canSend ? "Places.Ui.CoEdit.Send" : "Places.Ui.CoEdit.Retrieve"),
            ButtonDisabled = session != null ? manager.IsBusy : !idle || (canSend && away != null),
            ButtonTooltip = session != null
                ? Loc.Get("Places.Ui.Session.Leave.Tooltip")
                : missing ?? (canSend ? away : null) ?? Loc.Get(canSend ? "Places.Ui.CoEdit.Send.Tooltip" : "Places.Ui.CoEdit.Retrieve.Tooltip"),
            Menu = () =>
            {
                if (session != null)
                {
                    DrawLeaveEditingMenu(entry.PlaceId, leaveId);
                    return;
                }
                if (canSend && PlaceMenuRow(FontAwesomeIcon.Download, Loc.Get("Places.Ui.CoEdit.RetrieveAgain"), "retrieve", idle)) _ = manager.RetrieveAsync(entry.Id);
                if (newer && PlaceMenuRow(FontAwesomeIcon.PaperPlane, Loc.Get("Places.Ui.CoEdit.Send"), "send", idle && away == null, away)) SendDelegatedDecor(manager, entry.Id, sendId);
                DrawLeaveEditingMenu(entry.PlaceId, leaveId);
            },
        });
        if (action == PlaceRowAction.Button && session != null) _ = manager.LeaveSessionAsync();
        else if (action == PlaceRowAction.Button && canSend) SendDelegatedDecor(manager, entry.Id, sendId);
        else if (action == PlaceRowAction.Button) _ = manager.RetrieveAsync(entry.Id);

        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        using var pushId = ImRaii.PushId("prompts" + id);
        DrawDecorSession(manager, entry.Id, session, idle, away);
        if (session == null && DrawPlaceConfirm(sendId, Loc.Get("Places.Ui.CoEdit.Send.Confirm", owner), Loc.Get("Places.Ui.CoEdit.Send"), idle && away == null, CapsuleButtonRole.Normal))
        {
            _decorSendAccepted.Add(entry.Id);
            _ = manager.PublishEditedAsync(entry.Id);
        }
        if (session == null && DrawDecorEditPrompts(manager, entry, Loc.Get("Places.Ui.CoEdit.Conflict"), idle, away == null)) _ = manager.PublishEditedAsync(entry.Id, overwrite: true);
        DrawLeaveEditingConfirm(leaveId, entry.PlaceId, entry.PlaceName);
    }

    private string? AwayFrom(StageShareEntryDto entry)
        => PlaceKey.From(entry.Location) is { Kind: PlaceKind.Outdoor, IsResidential: true } ward
            && !HousingGroundService.IsInWard(ward, PlaceKey.From(_housingLocationPoll.Poll(_logger))) ? Loc.Get("Stages.Error.NotHere") : null;

    private static (string Text, bool NeedsAttention) DescribeSession(StageShareManager manager, DecorSession session, string? path)
    {
        if (session.IsOffline) return (Loc.Get("Places.Ui.Session.Offline"), true);
        if (session.IsSyncing || (session.SyncedAt == null && !session.HasFailed)) return (Loc.Get("Places.Ui.Session.Syncing"), false);
        if (manager.IsSessionAwaitingConfirmation) return (Loc.Get("Places.Ui.Session.Confirm"), true);
        if (session.HasFailed) return (Loc.Get("Places.Ui.Session.Failed"), true);
        if (session.IsWaitingForEditor) return (Loc.Get("Places.Ui.Session.Waiting"), true);
        if (session.NeedsSync) return (Loc.Get("Places.Ui.Session.Syncing"), false);
        return (Loc.Get("Places.Ui.Session.Live", Path.GetFileNameWithoutExtension(path ?? string.Empty), session.SyncedAt?.ToString("t", Loc.CurrentCulture) ?? string.Empty), false);
    }

    private void DrawDecorSession(StageShareManager manager, Guid shareId, DecorSession? session, bool idle, string? away)
    {
        if (session == null)
        {
            bool canJoin = idle && away == null;
            using (ImRaii.Disabled(!canJoin))
            {
                if (CapsuleButton.DrawInline(Loc.Get("Places.Ui.Session.Join"), FontAwesomeIcon.Users) && canJoin)
                {
                    _placeConfirm = string.Empty;
                    _ = manager.JoinSessionAsync(shareId);
                }
            }
            UiSharedService.AttachToolTip(away ?? Loc.Get(manager.Session == null ? "Places.Ui.Session.Join.Tooltip" : "Places.Ui.Session.Join.Switch"));
            ImGuiHelpers.ScaledDummy(4f);
            return;
        }

        List<string> others = [.. session.Participants.Where(p => !string.Equals(p.UID, _apiController.UID, StringComparison.Ordinal)).Select(p => FormatOwner(p.UID, p.Alias ?? string.Empty))];
        UiSharedService.ColorTextWrapped(others.Count == 0 ? Loc.Get("Places.Ui.Session.Alone") : Loc.Get("Places.Ui.Session.With", string.Join(", ", others)),
            others.Count == 0 ? ImGuiColors.DalamudGrey : ImGuiColors.HealerGreen,
            ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - HubPagePadding * ImGuiHelpers.GlobalScale);
        UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Session.Automatic"), ImGuiColors.DalamudGrey,
            ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - HubPagePadding * ImGuiHelpers.GlobalScale);
        ImGuiHelpers.ScaledDummy(4f);
    }

    private void DrawNpcSession(HousingScenarioManager manager, Guid shareId, string? blocked)
    {
        using var pushId = ImRaii.PushId("npcSession" + shareId.ToString("N"));
        float wrap = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - HubPagePadding * ImGuiHelpers.GlobalScale;
        if (manager.Session is not { } session || session.ShareId != shareId)
        {
            bool canJoin = blocked == null && !manager.IsBusy;
            using (ImRaii.Disabled(!canJoin))
            {
                if (CapsuleButton.DrawInline(Loc.Get("Places.Ui.Session.Join"), FontAwesomeIcon.Users) && canJoin)
                {
                    _placeConfirm = string.Empty;
                    _ = RunLibraryTask(() => manager.JoinSessionAsync(shareId));
                }
            }
            UiSharedService.AttachToolTip(blocked ?? Loc.Get(manager.Session == null ? "Places.Ui.Session.Npc.Join.Tooltip" : "Places.Ui.Session.Npc.Join.Switch"));
            ImGuiHelpers.ScaledDummy(4f);
            return;
        }

        List<string> others = [.. session.Participants.Where(p => !string.Equals(p.UID, _apiController.UID, StringComparison.Ordinal)).Select(p => FormatOwner(p.UID, p.Alias ?? string.Empty))];
        var start = ImGui.GetCursorPos();
        string edit = Loc.Get("Places.Ui.Edit");
        float gap = 10f * ImGuiHelpers.GlobalScale;
        float buttonLeft = _placeRowButtonRight - CapsuleButton.MeasureWidth(edit);
        bool isBeside = buttonLeft - gap - start.X >= PlaceRowTitleMinWidth * ImGuiHelpers.GlobalScale;
        if (isBeside)
        {
            ImGui.SetCursorPos(new Vector2(buttonLeft, start.Y));
            DrawSessionEditButton(edit, session.SceneId, blocked);
            ImGui.SetCursorPos(start);
            ImGui.AlignTextToFramePadding();
        }
        UiSharedService.ColorTextWrapped(others.Count == 0 ? Loc.Get("Places.Ui.Session.Alone") : Loc.Get("Places.Ui.Session.With", string.Join(", ", others)),
            others.Count == 0 ? ImGuiColors.DalamudGrey : ImGuiColors.HealerGreen, isBeside ? buttonLeft - gap : wrap);
        if (isBeside) ImGui.SetCursorPosY(MathF.Max(ImGui.GetCursorPosY(), start.Y + ImGui.GetFrameHeightWithSpacing()));
        else DrawSessionEditButton(edit, session.SceneId, blocked);
        UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.Session.Npc.Automatic"), ImGuiColors.DalamudGrey, wrap);
        if (!session.IsSyncing && (session.PendingProblem ?? session.Error) is { } problem)
        {
            UiSharedService.ColorTextWrapped(problem, ImGuiColors.DalamudYellow, wrap);
            if (session.PendingProblem != null && CapsuleButton.DrawInline(Loc.Get("Places.Ui.Ground.PublishAnyway"), role: CapsuleButtonRole.Warning)) manager.ConfirmSession();
        }
        ImGuiHelpers.ScaledDummy(4f);
    }

    private void DrawSessionEditButton(string label, string sceneId, string? blocked)
    {
        using (ImRaii.Disabled(blocked != null))
        {
            if (CapsuleButton.DrawInline(label) && blocked == null) Mediator.Publish(new OpenHousingNpcEditorMessage(sceneId));
        }
        if (blocked != null) UiSharedService.AttachToolTip(blocked);
    }

    private void SendDelegatedDecor(StageShareManager manager, Guid shareId, string confirmId)
    {
        manager.DismissEditPrompts(shareId);
        if (_decorSendAccepted.Contains(shareId)) _ = manager.PublishEditedAsync(shareId);
        else _placeConfirm = confirmId;
    }

    private static ConflictChoice DrawConflictPrompt(string text, string forceLabel, bool canRetrieve, bool canForce, string? retrieveLabel = null)
    {
        using var pushId = ImRaii.PushId("conflict");
        string retrieve = retrieveLabel ?? Loc.Get("Places.Ui.CoEdit.RetrieveVersion");
        var choice = ConflictChoice.None;
        UiSharedService.ColorTextWrapped(text, ImGuiColors.DalamudYellow,
            ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - HubPagePadding * ImGuiHelpers.GlobalScale);
        ImGuiHelpers.ScaledDummy(2f);
        if (CapsuleButton.DrawInline(Loc.Get("Common.Cancel"))) choice = ConflictChoice.Cancel;
        if (forceLabel.Length > 0)
        {
            CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(forceLabel));
            using (ImRaii.Disabled(!canForce))
            {
                if (CapsuleButton.DrawInline(forceLabel, role: CapsuleButtonRole.Warning) && canForce) choice = ConflictChoice.Force;
            }
        }
        CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(retrieve));
        using (ImRaii.Disabled(!canRetrieve))
        {
            if (CapsuleButton.DrawInline(retrieve) && canRetrieve) choice = ConflictChoice.Retrieve;
        }
        ImGuiHelpers.ScaledDummy(4f);
        return choice;
    }

    private bool DrawDecorEditPrompts(StageShareManager manager, StageShareEntryDto entry, string conflict, bool canAct, bool canForce = true)
    {
        string forceId = "overwrite" + entry.Id.ToString("N");
        if (manager.IsLocalChangePending(entry.Id))
        {
            var replace = DrawConflictPrompt(Loc.Get("Places.Ui.CoEdit.LocalChanges"), string.Empty, canAct, canForce: false, Loc.Get("Places.Ui.CoEdit.ReplaceFile"));
            if (replace == ConflictChoice.Cancel) manager.DismissEditPrompts(entry.Id);
            else if (replace == ConflictChoice.Retrieve) _ = manager.RetrieveAsync(entry.Id, discardLocalChanges: true);
            return false;
        }
        if (!manager.IsConflictPending(entry.Id)) return false;
        if (string.Equals(_placeConfirm, forceId, StringComparison.Ordinal))
            return DrawPlaceConfirm(forceId, Loc.Get("Places.Ui.CoEdit.Force.Confirm"), Loc.Get("HousingNpc.Editor.ForceRepublish"), canAct && canForce);

        var choice = DrawConflictPrompt(conflict, Loc.Get("HousingNpc.Editor.ForceRepublish"), canAct, canAct && canForce);
        if (choice == ConflictChoice.Cancel) manager.DismissEditPrompts(entry.Id);
        else if (choice == ConflictChoice.Retrieve) _ = manager.RetrieveAsync(entry.Id);
        else if (choice == ConflictChoice.Force) _placeConfirm = forceId;
        return false;
    }

    private bool DrawSceneConflict(HousingScenarioManager manager, string sceneId, string title, bool canForce)
    {
        string forceId = "force" + sceneId;
        if (string.Equals(_placeConfirm, forceId, StringComparison.Ordinal))
            return DrawPlaceConfirm(forceId, Loc.Get("Places.Ui.CoEdit.Force.Confirm"), Loc.Get("HousingNpc.Editor.ForceRepublish"), canForce && !manager.IsBusy);
        if (string.Equals(_placeConfirm, SceneRetrieveId(sceneId), StringComparison.Ordinal))
        {
            DrawSceneRetrieveConfirm(manager, sceneId, title);
            return false;
        }

        var choice = DrawConflictPrompt(Loc.Get("Places.Ui.CoEdit.Conflict"), Loc.Get("HousingNpc.Editor.ForceRepublish"), !manager.IsBusy, canForce && !manager.IsBusy);
        if (choice == ConflictChoice.Cancel) manager.ClearError();
        else if (choice == ConflictChoice.Retrieve) _placeConfirm = SceneRetrieveId(sceneId);
        else if (choice == ConflictChoice.Force) _placeConfirm = forceId;
        return false;
    }

    private static string SceneRetrieveId(string sceneId) => "retrieve" + sceneId;

    private void DrawSceneRetrieveConfirm(HousingScenarioManager manager, string sceneId, string title)
    {
        if (DrawPlaceConfirm(SceneRetrieveId(sceneId), Loc.Get("Places.Ui.CoEdit.Scene.Retrieve.Confirm", title), Loc.Get("Places.Ui.CoEdit.RetrieveVersion"), !manager.IsBusy))
            _ = manager.RetrieveOwnSceneAsync(sceneId);
    }

    private void DrawLeaveEditingMenu(Guid? placeId, string confirmId)
    {
        if (placeId != null && PlaceMenuRow(FontAwesomeIcon.SignOutAlt, Loc.Get("Places.Ui.CoEdit.Leave"), "leave", !_placeManager!.IsBusy, destructive: true))
            _placeConfirm = confirmId;
    }

    private void DrawLeaveEditingConfirm(string confirmId, Guid? placeId, string placeName)
    {
        if (placeId is not { } id) return;
        string name = string.IsNullOrWhiteSpace(placeName) ? Loc.Get("Places.Ui.Untitled") : PlaceTitleText.WithoutMark(placeName);
        if (DrawPlaceConfirm(confirmId, Loc.Get("Places.Ui.CoEdit.Leave.Confirm", name), Loc.Get("Places.Ui.CoEdit.Leave"), !_placeManager!.IsBusy))
            _ = _placeManager.LeaveEditingAsync(id);
    }
}
