namespace UmbraSync.Modules.Housing.Services;

public sealed record VisitPlan(IReadOnlyList<PlaceElement> Active, IReadOnlyList<VisitShare> Shown, IReadOnlyList<VisitShare> Missing, bool HidesNpcs)
{
    public bool CanShow => Active.Count == 0 || Missing.Count > 0 || HidesNpcs;
    public bool CanHide => !CanShow && Shown.Count > 0;
}

public sealed class VisitDisplays(ArrivalOfferService offers, VisitShareSource visits, VisitSwitches switches, DecorNpcService decorNpcs)
{
    private static readonly VisitSwitch[] _all = Enum.GetValues<VisitSwitch>();

    public bool IsOn(VisitShare share) => offers.IsOn(share) || visits.IsSceneCovered(share);

    public IReadOnlySet<VisitSwitch> OffIn(VisitPack pack) => _all.Where(which => switches.IsOff(pack, which)).ToHashSet();

    public VisitNpcs NpcsOf(VisitPack pack) => VisitNpcs.Of(pack, decorNpcs.StateOf(pack.Shares.Where(s => s.Element == PlaceElement.Decor).Select(s => s.Id)), visits.IsShown);

    public VisitPlan PlanOf(VisitPack pack, IReadOnlySet<VisitSwitch> off)
    {
        var npcs = NpcsOf(pack);
        List<PlaceElement> active = [.. npcs.Elements.Where(IsActive)];
        List<VisitShare> shown = [.. pack.Shares.Where(s => visits.IsShown(s) || visits.IsSceneCovered(s))];
        List<VisitShare> missing = [.. active.Where(e => visits.CanShow(e) && !off.Contains(VisitSwitches.Of(e)) && !shown.Exists(s => s.Element == e)).Select(e => switches.PreferredIn(pack, e)).OfType<VisitShare>()];
        return new VisitPlan(active, shown, missing, npcs.IsDecorHidden && !off.Contains(VisitSwitch.DecorNpc));

        bool IsActive(PlaceElement element)
        {
            if (!off.Contains(VisitSwitches.Of(element)) && (element != PlaceElement.Npc || pack.Elements.Contains(element))) return true;
            return element == PlaceElement.Npc && npcs.HasDecor && !off.Contains(VisitSwitch.DecorNpc);
        }
    }

    public async Task ShowAsync(VisitPack pack, VisitShare share)
    {
        switches.Choose(pack, share);
        offers.Supersede(share.Id, share.Element, isPicked: false);
        if (share.Element == PlaceElement.Npc) await visits.UncoverScenesAsync().ConfigureAwait(false);
        await visits.ShowAsync(share).ConfigureAwait(false);
    }

    public async Task ShowAsync(VisitPack pack)
    {
        var plan = PlanOf(pack, OffIn(pack));
        if (plan.Active.Count == 0)
        {
            switches.TurnOn(pack, _all);
            plan = PlanOf(pack, OffIn(pack));
        }
        if (plan.Missing.Count > 0) offers.AcceptPackByHand(pack, plan.Missing);
        decorNpcs.Reveal(pack.Shares.Select(s => s.Id));
        foreach (var share in plan.Missing) offers.Supersede(share.Id, share.Element, isPicked: false);
        if (plan.Missing.Any(s => s.Element == PlaceElement.Npc)) await visits.UncoverScenesAsync().ConfigureAwait(false);
        await Task.WhenAll(plan.Missing.Select(visits.ShowAsync)).ConfigureAwait(false);
    }

    public Task KeepCoveredAsync(VisitPack pack, VisitShare share)
    {
        switches.Choose(pack, share);
        offers.Supersede(share.Id, share.Element, isPicked: false);
        return visits.ShowAsync(share);
    }

    public Task HideAsync(VisitPack pack, VisitShare share)
    {
        if (pack.Listed(share.Element).FirstOrDefault(s => s.Id != share.Id && IsOn(s)) is { } kept) switches.Choose(pack, kept);
        else switches.TurnOff(pack, VisitSwitches.Of(share.Element));
        return RetireAsync([share]);
    }

    public Task HideAsync(VisitPack pack)
    {
        switches.TurnOff(pack, _all);
        return RetireAsync(pack.Shares);
    }

    public Task ShowNpcsAsync(VisitPack pack, VisitNpcs npcs)
    {
        switches.TurnOn(pack, npcs.Switches);
        if (npcs.HasDecor) decorNpcs.SetHidden(npcs.Decor.ShareId, false);
        return npcs.SceneToShow is { } scene ? ShowAsync(pack, scene) : Task.CompletedTask;
    }

    public Task HideNpcsAsync(VisitPack pack, VisitNpcs npcs)
    {
        switches.TurnOff(pack, npcs.Switches);
        return RetireAsync(npcs.Scenes);
    }

    private async Task RetireAsync(IEnumerable<VisitShare> shares)
    {
        var kept = shares.Where(IsOn).ToList();
        foreach (var share in kept) offers.Decline(share);
        foreach (var share in kept) await visits.UncoverAsync(share).ConfigureAwait(false);
        await Task.WhenAll(kept.Select(visits.HideAsync)).ConfigureAwait(false);
    }
}
