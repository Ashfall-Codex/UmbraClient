using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Collections.Frozen;
using System.Numerics;
using UmbraSync.API.Dto.Place;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private readonly Dictionary<PlaceKind, PlaceVisit> _placeVisits = [];

    private sealed class PlaceVisit
    {
        public PlaceKey? Key { get; set; }
        public VisitPacks Packs { get; } = new();
        public HashSet<string> Away { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlySet<VisitSwitch>> Off { get; } = new(StringComparer.Ordinal);
        public long PacksAt { get; set; } = -PlaceSnapshotLifetimeMs;
    }

    private PlaceVisit TrackPlaceVisit(PlaceKind kind, PlaceKey here)
    {
        if (!_placeVisits.TryGetValue(kind, out var visit)) _placeVisits[kind] = visit = new PlaceVisit();
        if (visit.Key != here.Area)
        {
            visit.Key = here.Area;
            visit.Packs.Clear();
            visit.Away.Clear();
            visit.Off.Clear();
            visit.PacksAt = -PlaceSnapshotLifetimeMs;
        }

        long now = Environment.TickCount64;
        if (now - visit.PacksAt < PlaceSnapshotLifetimeMs) return visit;

        visit.PacksAt = now;
        visit.Packs.Update(_visitShares!.At(here).Where(s => s.OwnerUid.Length > 0 && !string.Equals(s.OwnerUid, _apiController.UID, StringComparison.Ordinal)), now);
        foreach (var pack in visit.Packs.All.Where(p => p.Shares.Count > 0))
        {
            visit.Off[pack.Key] = _visitDisplays!.OffIn(pack);
            if (kind == PlaceKind.Indoor || _arrivalOffers?.IsNearby(pack) != false) visit.Away.Remove(pack.Key);
            else visit.Away.Add(pack.Key);
        }
        return visit;
    }

    private VisitPack? FindVisitPack(PlaceNavigation navigation, PlaceKind kind, PlaceKey? here)
        => here is { } key ? TrackPlaceVisit(kind, key).Packs.Find(navigation.VisitKey) : null;

    private bool IsVisitOwnerTrusted(string uid) => _pairManager.GetPairByUID(uid) != null;

    private IReadOnlySet<VisitSwitch> VisitOffIn(PlaceKind kind, VisitPack pack)
        => _placeVisits.TryGetValue(kind, out var visit) && visit.Off.TryGetValue(pack.Key, out var off) ? off : FrozenSet<VisitSwitch>.Empty;

    private void RunVisitAction(PlaceKind kind, Func<Task> action)
    {
        _ = RunLibraryTask(action);
        if (_placeVisits.TryGetValue(kind, out var visit)) visit.PacksAt = -PlaceSnapshotLifetimeMs;
    }

    private void DrawPlaceVisits(PlaceNavigation navigation, PlaceKind kind, PlaceKey? here)
    {
        if (here is not { } key) return;

        var visit = TrackPlaceVisit(kind, key);
        var packs = visit.Packs.All;
        DrawVisitGroup(navigation, kind, "Places.Ui.Visit", [.. packs.Where(p => !visit.Away.Contains(p.Key))]);
        DrawVisitGroup(navigation, kind, "Places.Ui.Visit.Away", [.. packs.Where(p => visit.Away.Contains(p.Key))]);

        _housingScenarioManager!.KeepDelegationsFresh();
        var scenes = _housingScenarioManager.GetEditableSharesHere().Where(s => KindOf(s.Location) == kind).ToList();
        var decors = _stageShareManager!.DelegatedToMe.Where(s => PlaceKey.From(s.Location)?.Area == key.Area).ToList();
        if (scenes.Count + decors.Count > 0)
        {
            DrawPlaceGroupTitle(Loc.Get("Places.Ui.Shared"), false, false);
            BeginPlainCard();
            for (int i = 0; i < scenes.Count; i++)
            {
                var entry = scenes[i];
                var session = _housingScenarioManager.IsInSession(entry.Id) ? _housingScenarioManager.Session : null;
                var (state, needsAttention) = session?.Describe() ?? (FormatOwner(entry.OwnerUid, entry.OwnerAlias), false);
                var row = new PlaceRow(FontAwesomeIcon.UserShield, Loc.Get("Places.Ui.Visit.Delegated"), ScenarioTitle(entry) + " · " + state)
                {
                    SubtitleColor = needsAttention ? ImGuiColors.DalamudYellow : null,
                    Button = session == null ? null : Loc.Get("Places.Ui.Session.Leave"),
                    ButtonDisabled = _housingScenarioManager.IsBusy,
                    ButtonTooltip = session == null ? null : Loc.Get("Places.Ui.Session.Npc.Leave.Tooltip"),
                    Openable = true,
                    Divided = i < scenes.Count - 1 || decors.Count > 0,
                    Tooltip = Loc.Get("Places.Ui.Visit.Delegated.Subtitle"),
                };
                var action = DrawPlaceRow("delegated-" + entry.Id.ToString("N"), row);
                if (action == PlaceRowAction.Button && session != null) _ = RunLibraryTask(_housingScenarioManager.LeaveSessionAsync);
                else if (action == PlaceRowAction.Open && !_housingScenarioManager.IsBusy)
                    RunVisitAction(kind, () => _housingScenarioManager.EditSharedSceneAsync(entry.Id));
                using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
                DrawNpcSession(_housingScenarioManager, entry.Id, null);
            }
            for (int i = 0; i < decors.Count; i++) DrawDelegatedDecorRow(decors[i], i < decors.Count - 1);
            EndPlainCard();
        }
    }

    private void DrawVisitGroup(PlaceNavigation navigation, PlaceKind kind, string titleKey, List<VisitPack> packs)
    {
        if (packs.Count == 0) return;
        DrawPlaceGroupTitle(Loc.Get(titleKey), false, false);
        BeginPlainCard();
        for (int i = 0; i < packs.Count; i++) DrawVisitPackRow(navigation, kind, packs[i], i < packs.Count - 1);
        EndPlainCard();
    }

    private static string VisitPackTitle(VisitPack pack) => pack.Name.Length == 0 ? Loc.Get("Places.Ui.Untitled") : pack.Name;

    private string FormatVisitOwner(VisitPack pack) => FormatOwner(pack.OwnerUid, pack.OwnerAlias);

    private void DrawVisitPackRow(PlaceNavigation navigation, PlaceKind kind, VisitPack pack, bool divided)
    {
        var plan = _visitDisplays!.PlanOf(pack, VisitOffIn(kind, pack));
        string subtitle = plan.Active.Count == 0 ? Loc.Get("Places.Ui.Visit.Off") : string.Join(", ", plan.Active.Select(e => Loc.Get(PlaceElementShortKey(e))));
        string? button = plan.CanHide ? Loc.Get("Places.Ui.Hide") : null;
        if (plan.CanShow) button = Loc.Get("Places.Ui.Show");

        var action = DrawPlaceRow(pack.Key, new PlaceRow(PlaceIcon(kind), VisitPackTitle(pack), subtitle)
        {
            Openable = true,
            Muted = plan.Shown.Count == 0,
            Divided = divided,
            Tooltip = IsVisitOwnerTrusted(pack.OwnerUid) ? null : Loc.Get("Places.Ui.Visit.Offer.Tooltip"),
            Detail = FormatVisitOwner(pack),
            Button = button,
            ButtonDisabled = plan.CanShow && plan.Active.Any(IsVisitElementBusy),
            ButtonTooltip = plan.CanShow ? VisitSwitchTooltip(plan.Missing.OrderByDescending(m => m.Element != PlaceElement.Decor).FirstOrDefault(_visitShares!.Replaces)) : Loc.Get("Places.Ui.Visit.Switch.Tooltip"),
        });
        if (action == PlaceRowAction.Open)
        {
            navigation.VisitKey = pack.Key;
            GoToPlaceView(navigation, PlaceView.Visit);
        }
        else if (action == PlaceRowAction.Button)
        {
            RunVisitAction(kind, () => plan.CanShow ? _visitDisplays.ShowAsync(pack) : _visitDisplays.HideAsync(pack));
        }
    }

    private void DrawVisitPack(PlaceNavigation navigation, PlaceKind kind, VisitPack pack)
    {
        if (DrawPlaceBack(Loc.Get(kind == PlaceKind.Indoor ? "CharaDataHub.Nav.Indoor" : "CharaDataHub.Nav.Outdoor")))
        {
            GoToPlaceView(navigation, PlaceView.List);
            return;
        }

        bool trusted = IsVisitOwnerTrusted(pack.OwnerUid);
        DrawVisitPackHeading(pack, trusted);
        DrawDecorStatus(_housingScenarioManager!.LastError, _housingShareManager_housing!.LastError);

        var npcs = _visitDisplays!.NpcsOf(pack);
        BeginPlainCard();
        for (int i = 0; i < npcs.Elements.Count; i++)
        {
            var element = npcs.Elements[i];
            bool divided = i < npcs.Elements.Count - 1;
            if (element == PlaceElement.Npc) DrawVisitNpcs(kind, pack, npcs, divided);
            else DrawVisitShares(kind, pack, element, divided);
        }
        EndPlainCard();
    }

    private void DrawVisitPackHeading(VisitPack pack, bool trusted)
    {
        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        string name = VisitPackTitle(pack);
        string title;
        using (_uiSharedService.UidFont.Push())
            title = UiSharedService.TruncateToWidth(name, ImGui.GetContentRegionAvail().X - HubPagePadding * ImGuiHelpers.GlobalScale);
        _uiSharedService.BigText(title);
        if (title.Length != name.Length) UiSharedService.AttachToolTip(name);

        string owner = FormatVisitOwner(pack);
        UiSharedService.ColorTextWrapped(trusted ? owner : owner + " · " + Loc.Get("Places.Ui.Visit.Offer"), ImGuiColors.DalamudGrey);
        if (!trusted) UiSharedService.AttachToolTip(Loc.Get("Places.Ui.Visit.Offer.Tooltip"));
        ImGuiHelpers.ScaledDummy(4f);
    }

    private bool IsVisitShareShown(VisitShare share) => _visitShares!.IsShown(share);

    private bool IsVisitElementBusy(PlaceElement element) => element switch
    {
        PlaceElement.Furniture => _housingShareManager_housing!.IsBusy,
        PlaceElement.Npc => _housingScenarioManager!.IsOperating,
        _ => _stageShareManager!.IsBusy,
    };

    private string DescribeVisitShare(VisitShare share, bool on, bool off)
    {
        if (IsVisitSceneCovered(share)) return Loc.Get("Places.Ui.Visit.Npc.Covered");
        if (share.Element == PlaceElement.Decor && _stageShareManager!.IsCoveredByCopy(share.Id)) return Loc.Get("Places.Ui.CoEdit.Covered");
        if (!on) return Loc.Get(off ? "Places.Ui.Visit.Off" : "Places.Ui.NotShown");
        if (IsVisitShareShown(share)) return Loc.Get("Places.Ui.Visit.Applied");
        return Loc.Get(IsVisitElementBusy(share.Element) ? "Places.Ui.Loading" : "Places.Ui.NotShown");
    }

    private bool IsVisitSceneCovered(VisitShare share) => share.Element == PlaceElement.Npc && _housingScenarioManager!.IsCoveredByCopy(share.Id);

    private string VisitSwitchTooltip(VisitShare? toShow)
        => Loc.Get(toShow != null && _visitShares!.Replaces(toShow) ? ReplacedTooltipKey(toShow.Element) : "Places.Ui.Visit.Switch.Tooltip");

    private string ReplacedTooltipKey(PlaceElement element)
        => element == PlaceElement.Decor && _stageShareManager!.ShowsSeveral ? "Places.Ui.Visit.Show.Several" : "Places.Ui.Visit.Show.Tooltip";

    private string? VisitShareNote(VisitShare share)
        => share.Element == PlaceElement.Decor && _stageShareManager!.AvailableStages.FirstOrDefault(s => s.Id == share.Id)?.Description is { Length: > 0 } note ? note : null;

    private void DrawVisitShares(PlaceKind kind, VisitPack pack, PlaceElement element, bool divided)
    {
        var shares = pack.Listed(element);
        bool off = VisitOffIn(kind, pack).Contains(VisitSwitches.Of(element));
        string? missing = MissingPluginFor(element);
        if (shares.Count == 0) DrawVisitAbsentRow(element, off, divided);

        for (int i = 0; i < shares.Count; i++)
        {
            var share = shares[i];
            bool on = _visitDisplays!.IsOn(share);
            bool named = share.Description.Length > 0 && (element == PlaceElement.Decor || shares.Count > 1);
            int npcsOnScreen = element == PlaceElement.Npc && IsVisitShareShown(share) ? CountSharedSceneNpcs() : 0;
            var (state, tooltip, _) = WithCrowdWarning((missing ?? DescribeVisitShare(share, on, off), VisitShareNote(share), ImGuiColors.DalamudGrey), npcsOnScreen, canHide: true);
            var action = DrawPlaceRow(share.Id.ToString("N"), WithSceneEditing(new PlaceRow(PlaceElementIcon(element), PlaceElementTitle(element), named ? share.Description + " · " + state : state)
                {
                    Switch = on,
                    SwitchDisabled = missing != null,
                    SwitchTooltip = missing ?? VisitSwitchTooltip(on ? null : share),
                    Muted = !on,
                    Unavailable = missing != null,
                    Divided = divided || i < shares.Count - 1,
                    Tooltip = tooltip,
                }, element == PlaceElement.Npc ? share : null));
            if (action == PlaceRowAction.Toggle) RunVisitAction(kind, () => on ? _visitDisplays.HideAsync(pack, share) : _visitDisplays.ShowAsync(pack, share));
            else if (action == PlaceRowAction.Button) RunVisitAction(kind, () => EditSharedSceneAsync(pack, share));
        }
    }

    private void DrawVisitAbsentRow(PlaceElement element, bool off, bool divided)
    {
        string? missing = MissingPluginFor(element);
        DrawPlaceRow(element.ToString(), new PlaceRow(PlaceElementIcon(element), PlaceElementTitle(element), missing ?? Loc.Get(off ? "Places.Ui.Visit.Off" : "Places.Ui.NotShown"))
        {
            Switch = !off,
            SwitchDisabled = true,
            SwitchTooltip = missing,
            Muted = true,
            Unavailable = missing != null,
            Divided = divided,
        });
    }

    private void DrawVisitNpcs(PlaceKind kind, VisitPack pack, VisitNpcs npcs, bool divided)
    {
        if (npcs.Scenes.Count < 2)
        {
            DrawVisitNpcRow(kind, pack, npcs, string.Empty, divided);
            return;
        }

        DrawVisitShares(kind, pack, PlaceElement.Npc, divided || npcs.HasDecor);
        if (!npcs.HasDecor) return;
        string decor = pack.Shares.FirstOrDefault(s => s.Id == npcs.Decor.ShareId)?.Description ?? string.Empty;
        DrawVisitNpcRow(kind, pack, npcs.WithoutScenes(), decor, divided);
    }

    private void DrawVisitNpcRow(PlaceKind kind, VisitPack pack, VisitNpcs npcs, string origin, bool divided)
    {
        bool off = npcs.Switches.All(VisitOffIn(kind, pack).Contains);
        if (npcs.Scenes.Count == 0 && !npcs.HasDecor)
        {
            DrawVisitAbsentRow(PlaceElement.Npc, off, divided);
            return;
        }

        bool disabled = npcs.Scenes.Count == 0 && npcs.Decor.Status == DecorNpcStatus.Disabled;
        bool on = npcs.HidesDecor || npcs.Scenes.Any(_visitDisplays!.IsOn);
        int onScreen = npcs.Decor.Placed + (pack.Listed(PlaceElement.Npc).Any(IsVisitShareShown) ? CountSharedSceneNpcs() : 0);
        var (text, tooltip, color) = on || disabled
            ? WithCrowdWarning(DescribeVisitNpcs(npcs), onScreen, !npcs.Decor.Previewed)
            : (Loc.Get(off ? "Places.Ui.Visit.Off" : "Places.Ui.NotShown"), null, ImGuiColors.DalamudGrey);
        var scene = npcs.Scenes.Count == 0 ? null : npcs.Scenes[0];
        if (scene != null && IsVisitSceneCovered(scene)) (text, tooltip, color) = (Loc.Get("Places.Ui.Visit.Npc.Covered"), Loc.Get("Places.Ui.Visit.Npc.Covered.Tooltip"), ImGuiColors.DalamudGrey);
        var action = DrawPlaceRow("npcs", WithSceneEditing(new PlaceRow(PlaceElementIcon(PlaceElement.Npc), PlaceElementTitle(PlaceElement.Npc), origin.Length > 0 ? origin + " · " + text : text)
            {
                Switch = on,
                SwitchDisabled = disabled || npcs.Decor.Previewed,
                SwitchTooltip = VisitSwitchTooltip(on ? null : npcs.SceneToShow),
                Muted = !on,
                Divided = divided,
                Tooltip = tooltip,
                SubtitleColor = color,
            }, scene));
        if (action == PlaceRowAction.Toggle) RunVisitAction(kind, () => on ? _visitDisplays!.HideNpcsAsync(pack, npcs) : _visitDisplays!.ShowNpcsAsync(pack, npcs));
        else if (action == PlaceRowAction.Button && scene != null) RunVisitAction(kind, () => EditSharedSceneAsync(pack, scene));
    }

    private PlaceRow WithSceneEditing(PlaceRow row, VisitShare? scene)
    {
        var manager = _housingScenarioManager!;
        if (scene == null || _housingNpcScenarioService == null || !manager.GetEditableSharesHere().Any(s => s.Id == scene.Id)) return row;
        return row with
        {
            Button = Loc.Get("Places.Ui.Edit"),
            ButtonDisabled = manager.IsBusy,
            ButtonTooltip = Loc.Get("Places.Ui.Visit.Npc.Edit.Tooltip"),
        };
    }

    private async Task EditSharedSceneAsync(VisitPack pack, VisitShare share)
    {
        if (!await _housingScenarioManager!.EditSharedSceneAsync(share.Id).ConfigureAwait(false)) return;
        await _visitDisplays!.KeepCoveredAsync(pack, share).ConfigureAwait(false);
    }

    private int CountSharedSceneNpcs() => _housingNpcScenarioService?.CountInGroup(NpcGroupKey.HousingShared) ?? 0;

    private (string Text, string? Tooltip, Vector4 Color) DescribeVisitNpcs(VisitNpcs npcs)
    {
        var decor = npcs.Decor;
        int inScene = npcs.ShownScene == null ? 0 : CountSharedSceneNpcs();
        int placed = inScene + decor.Placed;
        int expected = inScene + decor.Expected;
        var state = DescribeShownNpcs(decor with { Placed = placed, Expected = expected });
        switch (decor.Status)
        {
            case DecorNpcStatus.Partial:
                return state;
            case DecorNpcStatus.Hidden when placed > 0:
                return (Loc.Get("DecorNpc.State.PartialCount", placed, expected), Loc.Get("Places.Ui.Visit.Npc.More.Tooltip"), ImGuiColors.DalamudGrey);
            case DecorNpcStatus.None or DecorNpcStatus.Shown or DecorNpcStatus.Hidden:
                if (placed > 0 && npcs.SceneToShow is { } scene && !_visitDisplays!.IsOn(scene))
                    return (Loc.Get("Places.Ui.Visit.Npc.More", placed), Loc.Get("Places.Ui.Visit.Npc.More.Tooltip"), ImGuiColors.DalamudGrey);
                if (placed > 0) return (Loc.Get("DecorNpc.State.Shown", placed), null, ImGuiColors.DalamudGrey);
                string text = npcs.ShownScene != null ? Loc.Get("Places.Ui.Visit.Applied")
                    : Loc.Get(IsVisitElementBusy(PlaceElement.Npc) ? "Places.Ui.Loading" : "Places.Ui.NotShown");
                return (text, null, ImGuiColors.DalamudGrey);
            default:
                return inScene > 0 ? (Loc.Get("DecorNpc.State.Shown", inScene) + " · " + state.Text, state.Tooltip, state.Color) : state;
        }
    }
}
