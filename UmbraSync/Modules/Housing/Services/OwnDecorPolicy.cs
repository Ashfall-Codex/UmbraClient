namespace UmbraSync.Modules.Housing.Services;

public sealed record OwnDecor(Guid ShareId, Guid? PlaceId, DateTime CreatedUtc, string? Path);

public sealed record OwnDecorChoice(IReadOnlySet<Guid> Shown, IReadOnlySet<Guid> InStagehand, IReadOnlySet<Guid> BehindEditor)
{
    public static readonly OwnDecorChoice None = new(new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>());
}

public static class OwnDecorPolicy
{
    public static IReadOnlySet<Guid> CoveredByCopies(IEnumerable<OwnDecor> copies, IReadOnlySet<string> visibleInStagehand, bool isEditorOpen)
        => copies.Where(c => c.Path != null && (isEditorOpen || visibleInStagehand.Contains(c.Path))).Select(c => c.ShareId).ToHashSet();

    public static OwnDecorChoice Choose(IEnumerable<OwnDecor> decorsHere, IReadOnlySet<Guid> shownPlaces, IReadOnlySet<string> visibleInStagehand,
        bool isEditorOpen)
    {
        HashSet<Guid> shown = [], inStagehand = [], behindEditor = [];
        foreach (var place in decorsHere.Where(d => d.PlaceId is { } id && shownPlaces.Contains(id)).GroupBy(d => d.PlaceId))
        {
            var decor = place.MaxBy(d => d.CreatedUtc)!;
            HashSet<Guid> target = isEditorOpen ? behindEditor : shown;
            if (decor.Path != null && visibleInStagehand.Contains(decor.Path)) target = inStagehand;
            target.Add(decor.ShareId);
        }
        return new OwnDecorChoice(shown, inStagehand, behindEditor);
    }
}
