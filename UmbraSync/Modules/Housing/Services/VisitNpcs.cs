namespace UmbraSync.Modules.Housing.Services;

public sealed record VisitNpcs(IReadOnlyList<PlaceElement> Elements, IReadOnlyList<VisitShare> Scenes, VisitShare? ShownScene, DecorNpcState Decor)
{
    public bool HasDecor => Decor.Status != DecorNpcStatus.None;
    public bool IsDecorHidden => Decor.Status == DecorNpcStatus.Hidden;
    public bool IsShown => ShownScene != null || Decor.Placed > 0;
    public VisitShare? SceneToShow => ShownScene == null ? Scenes.MaxBy(s => s.CreatedUtc) : null;

    public bool CanShow => SceneToShow != null || IsDecorHidden;
    public bool CanHide => !CanShow && (ShownScene != null || Decor is
    {
        Previewed: false,
        Status: DecorNpcStatus.Loading or DecorNpcStatus.Shown or DecorNpcStatus.Partial or DecorNpcStatus.LimitReached or DecorNpcStatus.Failed,
    });
    public bool HidesDecor => Decor is { Previewed: false, Status: not (DecorNpcStatus.None or DecorNpcStatus.Hidden or DecorNpcStatus.Disabled) };

    public static VisitNpcs Of(VisitPack pack, DecorNpcState decor, Func<VisitShare, bool> isShown)
    {
        List<VisitShare> scenes = [.. pack.Shares.Where(s => s.Element == PlaceElement.Npc)];
        var known = pack.Shares.Any(s => s.Element == PlaceElement.Decor && s.Id == decor.ShareId) ? decor : DecorNpcState.None;
        bool listed = known.Status == DecorNpcStatus.None || pack.Elements.Contains(PlaceElement.Npc);
        return new VisitNpcs(listed ? pack.Elements : [.. pack.Elements.Append(PlaceElement.Npc).Order()], scenes, scenes.Find(s => isShown(s)), known);
    }
}
