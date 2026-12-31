namespace UmbraSync.Modules.Housing.Services;

public sealed record VisitNpcs(IReadOnlyList<PlaceElement> Elements, IReadOnlyList<VisitShare> Scenes, VisitShare? ShownScene, DecorNpcState Decor)
{
    public IReadOnlyList<VisitSwitch> Switches { get; init; } = [VisitSwitch.Npc, VisitSwitch.DecorNpc];
    public bool HasDecor => Decor.Status != DecorNpcStatus.None;
    public bool IsDecorHidden => Decor.Status == DecorNpcStatus.Hidden;
    public VisitShare? SceneToShow => ShownScene == null ? Scenes.MaxBy(s => s.CreatedUtc) : null;
    public bool HidesDecor => Decor is { Previewed: false, Status: not (DecorNpcStatus.None or DecorNpcStatus.Hidden or DecorNpcStatus.Disabled) };

    public static VisitNpcs Of(VisitPack pack, DecorNpcState decor, Func<VisitShare, bool> isShown)
    {
        var scenes = pack.Listed(PlaceElement.Npc);
        var known = decor.HasNpcs && pack.Shares.Any(s => s.Element == PlaceElement.Decor && s.Id == decor.ShareId) ? decor : DecorNpcState.None;
        bool listed = known.Status == DecorNpcStatus.None || pack.Elements.Contains(PlaceElement.Npc);
        return new VisitNpcs(listed ? pack.Elements : [.. pack.Elements.Append(PlaceElement.Npc).Order()], scenes, scenes.FirstOrDefault(isShown), known);
    }

    public VisitNpcs WithoutScenes() => this with { Scenes = [], ShownScene = null, Switches = [VisitSwitch.DecorNpc] };
}
