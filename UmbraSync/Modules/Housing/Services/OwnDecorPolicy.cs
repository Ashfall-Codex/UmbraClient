using System.Numerics;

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

public sealed record ShownDecor(Guid Id, string OwnerUid, Guid? PlaceId, bool FromCatalog, IReadOnlyList<Vector3> Spots);

public static class DecorLimitPolicy
{
    public const int MaxShown = 3;
    private const float SameSpotDistance = 5f;

    public static IReadOnlyList<Guid> ToRemove(IReadOnlyList<ShownDecor> shown, ShownDecor incoming, int limit, Vector3? position)
    {
        List<ShownDecor> others = [.. shown.Where(d => d.Id != incoming.Id)];
        if (limit <= 1) return [.. others.Select(d => d.Id)];

        List<Guid> removed = [.. others.Where(d => IsSameDecor(d, incoming)).Select(d => d.Id)];
        others.RemoveAll(d => removed.Contains(d.Id));
        removed.AddRange(others.OrderByDescending(d => DistanceTo(d, position)).Take(Math.Max(0, others.Count - (limit - 1))).Select(d => d.Id));
        return removed;
    }

    public static ShownDecor Nearest(IReadOnlyList<ShownDecor> shown, Vector3? position) => shown.MinBy(d => DistanceTo(d, position))!;

    private static bool IsSameDecor(ShownDecor decor, ShownDecor other)
        => decor.OwnerUid.Length > 0 && string.Equals(decor.OwnerUid, other.OwnerUid, StringComparison.Ordinal)
            && ((decor.FromCatalog != other.FromCatalog && AreTogether(StageSpots.CenterOf(decor.Spots), StageSpots.CenterOf(other.Spots))) || (!decor.FromCatalog && !other.FromCatalog && decor.PlaceId == other.PlaceId));

    public static bool AreTogether(Vector3? first, Vector3? second)
        => first is not { } a || second is not { } b || Vector3.Distance(a, b) <= SameSpotDistance;

    private static float DistanceTo(ShownDecor decor, Vector3? position)
    {
        if (position is not { } from) return 0f;
        return decor.Spots.Count == 0 ? float.MaxValue : decor.Spots.Min(spot => Vector3.Distance(spot, from));
    }
}
