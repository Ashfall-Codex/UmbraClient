using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Extensions;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.API.Dto.User;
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
        public HashSet<string> Nearby { get; } = new(StringComparer.Ordinal);
        public long PacksAt { get; set; } = -PlaceSnapshotLifetimeMs;
    }

    private PlaceVisit TrackPlaceVisit(PlaceKind kind, PlaceKey here)
    {
        if (!_placeVisits.TryGetValue(kind, out var visit)) _placeVisits[kind] = visit = new PlaceVisit();
        if (visit.Key != here.Area)
        {
            visit.Key = here.Area;
            visit.Packs.Clear();
            visit.Nearby.Clear();
            visit.PacksAt = -PlaceSnapshotLifetimeMs;
        }

        long now = Environment.TickCount64;
        if (now - visit.PacksAt < PlaceSnapshotLifetimeMs) return visit;

        visit.PacksAt = now;
        visit.Packs.Update(_visitShares!.At(here).Where(s => s.OwnerUid.Length > 0 && !string.Equals(s.OwnerUid, _apiController.UID, StringComparison.Ordinal)),
            HasVisitSwitch, IsVisitElementOn, now);
        foreach (var pack in visit.Packs.All.Where(p => p.Shares.Count > 0))
        {
            if (kind == PlaceKind.Indoor || _arrivalOffers?.IsNearby(pack) != false) visit.Nearby.Add(pack.Key);
            else visit.Nearby.Remove(pack.Key);
        }
        return visit;
    }

    private VisitPack? FindVisitPack(PlaceNavigation navigation, PlaceKind kind, PlaceKey? here)
        => here is { } key ? TrackPlaceVisit(kind, key).Packs.Find(navigation.VisitKey) : null;

    private bool IsVisitOwnerTrusted(string uid) => _pairManager.GetPairByUID(uid) != null;

    private bool HasVisitSwitch(string uid, PlaceElement element)
        => element == PlaceElement.Decor || IsVisitOwnerTrusted(uid) || !IsVisitElementOn(uid, element);

    private void DrawPlaceVisits(PlaceNavigation navigation, PlaceKind kind, PlaceKey? here)
    {
        if (here is not { } key) return;

        var visit = TrackPlaceVisit(kind, key);
        var packs = visit.Packs.All;
        DrawVisitGroup(navigation, kind, "Places.Ui.Visit", [.. packs.Where(p => visit.Nearby.Contains(p.Key))]);
        DrawVisitGroup(navigation, kind, "Places.Ui.Visit.Away", [.. packs.Where(p => !visit.Nearby.Contains(p.Key))]);

        var delegated = _housingScenarioManager!.GetEditableSharesHere();
        if (delegated.Any(s => KindOf(s.Location) == kind))
        {
            if (packs.Count == 0) ImGuiHelpers.ScaledDummy(10f);
            BeginPlainCard();
            if (DrawPlaceRow("delegatedHere", new PlaceRow(FontAwesomeIcon.UserShield, Loc.Get("Places.Ui.Visit.Delegated"), Loc.Get("Places.Ui.Visit.Delegated.Subtitle")) { Openable = true }) == PlaceRowAction.Open)
                Mediator.Publish(new OpenHousingNpcEditorMessage(string.Empty));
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

    private string FormatVisitOwner(VisitPack pack)
    {
        string label = FormatPairLabel(pack.OwnerUid);
        return string.Equals(label, pack.OwnerUid, StringComparison.Ordinal) && pack.OwnerAlias.Length > 0 ? pack.OwnerAlias : label;
    }

    private VisitNpcs VisitNpcsOf(VisitPack pack) => VisitNpcs.Of(pack, _decorNpcService?.State ?? DecorNpcState.None, IsVisitShareShown);

    private void DrawVisitPackRow(PlaceNavigation navigation, PlaceKind kind, VisitPack pack, bool divided)
    {
        bool trusted = IsVisitOwnerTrusted(pack.OwnerUid);
        var npcs = VisitNpcsOf(pack);
        var enabled = npcs.Elements.Where(e => IsVisitElementOn(pack.OwnerUid, e)).ToList();
        var shown = pack.Shares.Where(IsVisitShareShown).ToList();
        var missing = enabled.Where(e => pack.Latest(e) != null && !shown.Exists(s => s.Element == e)).ToList();
        bool incomplete = missing.Count > 0 || npcs.IsDecorHidden;
        var hideable = incomplete ? [] : shown;
        string subtitle = enabled.Count == 0 ? Loc.Get("Places.Ui.Visit.Off") : string.Join(", ", enabled.Select(e => Loc.Get(PlaceElementShortKey(e))));

        var action = DrawPlaceRow(pack.Key, new PlaceRow(PlaceIcon(kind), VisitPackTitle(pack), subtitle)
        {
            Openable = true,
            Muted = shown.Count == 0,
            Divided = divided,
            Tooltip = trusted ? null : Loc.Get("Places.Ui.Visit.Offer.Tooltip"),
            Detail = FormatVisitOwner(pack),
            Button = incomplete ? Loc.Get("Places.Ui.Show") : hideable.Count > 0 ? Loc.Get("Places.Ui.Hide") : null,
            ButtonDisabled = enabled.Any(IsVisitElementBusy),
            ButtonTooltip = missing.Count > 0 ? Loc.Get("Places.Ui.Visit.Show.Tooltip") : null,
        });
        if (action == PlaceRowAction.Open)
        {
            navigation.VisitKey = pack.Key;
            GoToPlaceView(navigation, PlaceView.Visit);
        }
        else if (action == PlaceRowAction.Button)
        {
            var wanted = missing.Select(pack.Latest).OfType<VisitShare>().ToList();
            if (wanted.Count > 0) _arrivalOffers?.AcceptPackByHand(pack, wanted);
            if (incomplete) _decorNpcService?.Reveal(pack.Shares.Select(s => s.Id));
            foreach (var share in wanted) ShowVisitShare(share);
            foreach (var share in hideable) HideVisitShare(share);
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
        DrawPlaceErrors(_housingScenarioManager!.LastError, _housingShareManager_housing!.LastError, _stageShareManager!.LastError);

        var npcs = VisitNpcsOf(pack);
        BeginPlainCard();
        for (int i = 0; i < npcs.Elements.Count; i++)
        {
            var element = npcs.Elements[i];
            bool divided = i < npcs.Elements.Count - 1;
            if (element == PlaceElement.Npc) DrawVisitNpcs(pack, npcs, divided);
            else if (HasVisitSwitch(pack.OwnerUid, element)) DrawPlaceVisitElement(pack, element, divided);
            else DrawVisitShares(pack, element, divided);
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

    private void ShowVisitShare(VisitShare share)
    {
        _arrivalOffers?.Supersede(share.Id, share.Element);
        _ = RunLibraryTask(() => _visitShares!.ShowAsync(share));
    }

    private void HideVisitShare(VisitShare share)
    {
        _arrivalOffers?.Decline(share.Id);
        _ = share.Element switch
        {
            PlaceElement.Furniture => RemoveAppliedFurnitureAsync(_housingShareManager_housing!),
            PlaceElement.Npc => RunLibraryTask(() => _housingScenarioManager!.RemoveAppliedAsync()),
            _ => RunLibraryTask(() => _stageShareManager!.HideStageAsync(share.Id)),
        };
    }

    private void DrawVisitShares(VisitPack pack, PlaceElement element, bool divided)
    {
        var shares = pack.Shares.Where(s => s.Element == element).ToList();
        for (int i = 0; i < shares.Count; i++)
        {
            var share = shares[i];
            bool shown = IsVisitShareShown(share);
            string state = Loc.Get(shown ? "Places.Ui.Visit.Applied" : "Places.Ui.NotShown");
            string subtitle = shares.Count > 1 && share.Description.Length > 0 ? share.Description + " · " + state : state;
            if (DrawPlaceRow(share.Id.ToString("N"), new PlaceRow(PlaceElementIcon(element), PlaceElementTitle(element), subtitle)
                {
                    Muted = !shown,
                    Divided = divided || i < shares.Count - 1,
                    Button = Loc.Get(shown ? "Places.Ui.Hide" : "Places.Ui.Show"),
                    ButtonDisabled = IsVisitElementBusy(element),
                    ButtonTooltip = shown ? null : Loc.Get("Places.Ui.Visit.Show.Tooltip"),
                }) != PlaceRowAction.Button) continue;

            if (shown) HideVisitShare(share);
            else ShowVisitShare(share);
        }
    }

    private void DrawVisitNpcs(VisitPack pack, VisitNpcs npcs, bool divided)
    {
        if (npcs.Scenes.Count < 2 || HasVisitSwitch(pack.OwnerUid, PlaceElement.Npc))
        {
            DrawVisitNpcRow(pack, npcs, string.Empty, divided);
            return;
        }

        DrawVisitShares(pack, PlaceElement.Npc, divided || npcs.HasDecor);
        if (!npcs.HasDecor) return;
        string decor = pack.Shares.FirstOrDefault(s => s.Id == npcs.Decor.ShareId)?.Description ?? string.Empty;
        DrawVisitNpcRow(pack, npcs with { Scenes = [], ShownScene = null }, decor, divided);
    }

    private void DrawVisitNpcRow(VisitPack pack, VisitNpcs npcs, string origin, bool divided)
    {
        string uid = pack.OwnerUid;
        bool on = IsVisitElementOn(uid, PlaceElement.Npc);
        bool hasSwitch = HasVisitSwitch(uid, PlaceElement.Npc);
        bool canShow = on && npcs.CanShow;
        var (text, tooltip, color) = on ? DescribeVisitNpcs(npcs) : (Loc.Get("Places.Ui.Visit.Off"), null, ImGuiColors.DalamudGrey);
        var action = DrawPlaceRow("npcs", new PlaceRow(PlaceElementIcon(PlaceElement.Npc), PlaceElementTitle(PlaceElement.Npc), origin.Length > 0 ? origin + " · " + text : text)
        {
            Switch = hasSwitch ? on : null,
            SwitchTooltip = Loc.Get("Places.Ui.Visit.Switch.Tooltip"),
            Muted = hasSwitch ? !on : !npcs.IsShown,
            Divided = divided,
            Tooltip = tooltip,
            SubtitleColor = color,
            Button = canShow ? Loc.Get("Places.Ui.Show") : on && npcs.CanHide ? Loc.Get("Places.Ui.Hide") : null,
            ButtonDisabled = npcs.Scenes.Count > 0 && IsVisitElementBusy(PlaceElement.Npc),
            ButtonTooltip = canShow && npcs.SceneToShow != null ? Loc.Get("Places.Ui.Visit.Show.Tooltip") : null,
        });
        if (action == PlaceRowAction.Toggle) SetVisitElement(uid, PlaceElement.Npc, !on);
        else if (action == PlaceRowAction.Button && canShow) ShowVisitNpcs(npcs);
        else if (action == PlaceRowAction.Button) HideVisitNpcs(npcs);
    }

    private void ShowVisitNpcs(VisitNpcs npcs)
    {
        if (npcs.IsDecorHidden) _decorNpcService?.SetHidden(npcs.Decor.ShareId, false);
        if (npcs.SceneToShow is { } scene) ShowVisitShare(scene);
    }

    private void HideVisitNpcs(VisitNpcs npcs)
    {
        if (npcs.HidesDecor) _decorNpcService?.SetHidden(npcs.Decor.ShareId, true);
        if (npcs.ShownScene is { } scene) HideVisitShare(scene);
    }

    private (string Text, string? Tooltip, Vector4 Color) DescribeVisitNpcs(VisitNpcs npcs)
    {
        var decor = npcs.Decor;
        int inScene = npcs.ShownScene == null ? 0 : _housingNpcScenarioService?.CountInGroup(NpcGroupKey.HousingShared) ?? 0;
        int placed = inScene + decor.Placed;
        int expected = inScene + decor.Expected;
        var state = DescribeShownNpcs(decor with { Placed = placed, Expected = expected });
        switch (decor.Status)
        {
            case DecorNpcStatus.Partial:
                return state;
            case DecorNpcStatus.Hidden when placed > 0:
                return (Loc.Get("DecorNpc.State.PartialCount", placed, expected), null, ImGuiColors.DalamudGrey);
            case DecorNpcStatus.None or DecorNpcStatus.Shown or DecorNpcStatus.Hidden:
                string text = placed > 0 ? Loc.Get(npcs.SceneToShow == null ? "DecorNpc.State.Shown" : "Places.Ui.Visit.Npc.More", placed)
                    : npcs.CanShow ? Loc.Get("Places.Ui.NotShown")
                    : Loc.Get(npcs.ShownScene == null ? "Places.Ui.Visit.NotApplied" : "Places.Ui.Visit.Applied");
                return (text, null, ImGuiColors.DalamudGrey);
            default:
                return inScene > 0 ? (Loc.Get("DecorNpc.State.Shown", inScene) + " · " + state.Text, state.Tooltip, state.Color) : state;
        }
    }

    private bool IsVisitElementOn(string uid, PlaceElement element)
    {
        var configuration = _mareConfigService.Current;
        configuration.PairSyncOverrides.TryGetValue(uid, out var entry);
        return !(element switch
        {
            PlaceElement.Furniture => entry?.DisableHousingMods ?? configuration.DefaultDisableHousingMods,
            PlaceElement.Npc => entry?.DisableHousingScenarios ?? configuration.DefaultDisableHousingScenarios,
            _ => entry?.DisableStages ?? configuration.DefaultDisableStages,
        });
    }

    private void DrawPlaceVisitElement(VisitPack pack, PlaceElement element, bool divided)
    {
        string uid = pack.OwnerUid;
        bool on = IsVisitElementOn(uid, element);
        bool shown = pack.Shares.Any(s => s.Element == element && IsVisitShareShown(s));
        var offer = on && !shown && element != PlaceElement.Decor ? pack.Latest(element) : null;
        var stages = element == PlaceElement.Decor && on
            ? _stageShareManager!.AvailableStages.Where(s => pack.Shares.Any(p => p.Id == s.Id)).ToList()
            : [];
        string subtitle = !on ? Loc.Get("Places.Ui.Visit.Off")
            : element == PlaceElement.Decor ? FormatCount("Places.Ui.Decor.Count", stages.Count)
            : Loc.Get(shown ? "Places.Ui.Visit.Applied" : "Places.Ui.Visit.NotApplied");
        var action = DrawPlaceRow(element.ToString(), new PlaceRow(PlaceElementIcon(element), PlaceElementTitle(element), subtitle)
        {
            Switch = on,
            SwitchTooltip = Loc.Get("Places.Ui.Visit.Switch.Tooltip"),
            Muted = !on,
            Divided = divided && stages.Count == 0,
            Button = offer != null ? Loc.Get("Places.Ui.Show") : null,
            ButtonDisabled = IsVisitElementBusy(element),
            ButtonTooltip = Loc.Get("Places.Ui.Visit.Show.Tooltip"),
        });
        if (action == PlaceRowAction.Toggle) SetVisitElement(uid, element, !on);
        else if (action == PlaceRowAction.Button && offer != null) ShowVisitShare(offer);

        if (stages.Count > 0) DrawVisitStages(stages);
    }

    private void DrawVisitStages(List<StageShareEntryDto> stages)
    {
        var manager = _stageShareManager!;
        float indentWidth = (LibraryRowPadding + LibraryRowIconSize + 10f) * ImGuiHelpers.GlobalScale;
        using var indent = ImRaii.PushIndent(indentWidth, false);
        UiSharedService.ShiftContentRight(-LibraryRowPadding * ImGuiHelpers.GlobalScale);
        try
        {
            var applied = manager.AppliedStages;
            foreach (var entry in stages)
            {
                var match = applied.FirstOrDefault(a => a.ShareId == entry.Id);
                DrawStageRow(manager, entry.Id, entry.StageName, match?.Visible == true, match != null, null, entry.Description);
            }

            UiSharedService.ColorTextWrapped(Loc.Get("Stages.Here.Help"), ImGuiColors.DalamudGrey,
                ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
            if (applied.Count > 0)
            {
                using (ImRaii.Disabled(manager.IsBusy))
                {
                    if (CapsuleButton.DrawInline(Loc.Get("Stages.HideAll"))) _ = manager.HideAllAsync();
                }
                UiSharedService.AttachToolTip(Loc.Get("Stages.HideAll.Tooltip"));
            }
            ImGuiHelpers.ScaledDummy(4f);
        }
        finally
        {
            UiSharedService.ShiftContentRight(LibraryRowPadding * ImGuiHelpers.GlobalScale);
        }
    }

    private void SetVisitElement(string uid, PlaceElement element, bool on)
    {
        switch (element)
        {
            case PlaceElement.Furniture:
                Mediator.Publish(new PairSyncOverrideChanged(uid, null, null, null, !on));
                UpdatePairHousingPermission(uid, !on);
                Mediator.Publish(new HousingFurnitureRecheckMessage());
                if (!on && _housingShareManager_housing is { IsApplied: true } furniture && string.Equals(furniture.AppliedShareOwnerUid, uid, StringComparison.Ordinal))
                    _ = RemoveAppliedFurnitureAsync(furniture);
                break;
            case PlaceElement.Npc:
                Mediator.Publish(new PairSyncOverrideChanged(uid, null, null, null, null, !on));
                break;
            default:
                Mediator.Publish(new PairSyncOverrideChanged(uid, null, null, null, null, null, !on));
                break;
        }
    }

    private void UpdatePairHousingPermission(string uid, bool disabled)
    {
        var pair = _pairManager.DirectPairs.Find(p => string.Equals(p.UserData.UID, uid, StringComparison.Ordinal))?.UserPair;
        if (pair == null) return;
        var permissions = pair.OwnPermissions;
        permissions.SetDisableHousing(disabled);
        _ = RunLibraryTask(() => _apiController.UserSetPairPermissions(new UserPermissionsDto(new UserData(uid), permissions)));
    }
}
