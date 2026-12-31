using System.Numerics;
using UmbraSync.Services;

namespace UmbraSync.Modules.Housing.Services;

public enum GroundRefusal
{
    None,
    TooFar,
    TooFarAmongNeighbours,
    Neighbour,
}

public sealed record GroundProblem(string Message, bool CanOverride = false);

public sealed record GroundElement(string Name, IReadOnlyList<Vector3> Points);

public sealed record HousingGround(IReadOnlyList<Vector3> Plots, IReadOnlyList<HouseSize> Sizes, IReadOnlySet<int> Owned, uint District = 0)
{
    public static readonly IReadOnlyList<HouseSize> AllSizes = [HouseSize.Small, HouseSize.Medium, HouseSize.Large];

    public static float ReachOf(HouseSize size) => size switch
    {
        HouseSize.Small => 100f,
        HouseSize.Large => 200f,
        _ => 150f,
    };

    public static float NeighbourReachOf(uint district, HouseSize size)
    {
        var (small, medium, large) = district switch
        {
            339 => (55f, 80f, 100f),
            340 => (60f, 90f, 115f),
            341 => (50f, 70f, 95f),
            641 => (55f, 75f, 100f),
            _ => (70f, 100f, 130f),
        };
        return size switch
        {
            HouseSize.Small => small,
            HouseSize.Large => large,
            _ => medium,
        };
    }

    public static float MarginOf(HouseSize size) => size switch
    {
        HouseSize.Small => 15f,
        HouseSize.Large => 30f,
        _ => 20f,
    };

    public IReadOnlyList<HouseSize> GetOwnedSizes() => [.. OwnedHere.Select(SizeOf).Distinct().Order()];

    private IEnumerable<int> OwnedHere => Owned.Where(plot => plot >= 0 && plot < Plots.Count);

    public bool IsWithinReach(Vector3 point) => RefusalOf(point) is GroundRefusal.None or GroundRefusal.Neighbour;

    public bool IsOwnSide(Vector3 point) => NearestTo(point) is { } plot && Owned.Contains(plot) && IsNear(plot, point);

    public GroundRefusal RefusalOf(Vector3 point)
    {
        if (!StageNpcTransform.IsFinite(point) || !OwnedHere.Any(plot => IsNear(plot, point))) return GroundRefusal.TooFar;
        if (CloserNeighbour(point) == null) return GroundRefusal.None;
        return OwnedHere.Any(plot => DistanceTo(plot, point) <= NeighbourReachOf(District, SizeOf(plot))) ? GroundRefusal.Neighbour : GroundRefusal.TooFarAmongNeighbours;
    }

    public int? CloserNeighbour(Vector3 point) => NearestTo(point) is { } plot && !Owned.Contains(plot) ? plot : null;

    public int? HomeOf(IEnumerable<Vector3> spots)
        => spots.Select(HomeOf).OfType<int>().CountBy(plot => plot).OrderByDescending(home => home.Value).Select(home => (int?)home.Key).FirstOrDefault();

    public int? HomeOf(Vector3 spot) => NearestTo(spot) is { } plot && IsNear(plot, spot) ? plot : null;

    public bool IsFreeFor(int plot, Vector3 point, float slack = 0f)
        => StageNpcTransform.IsFinite(point) && DistanceTo(plot, point) <= ReachOf(SizeOf(plot)) + slack
            && Enumerable.Range(0, Plots.Count).All(other => EdgeDistanceTo(plot, point) - EdgeDistanceTo(other, point) <= 2f * slack);

    public bool FitsOnePlot(IReadOnlyCollection<Vector3> points)
    {
        if (points.Count == 0) return true;
        int[] occupied = [.. points.Select(PlotUnder).OfType<int>().Distinct()];
        if (occupied.Length > 1) return false;
        return (occupied.Length == 1 ? occupied[0] : NearestTo(points.First())) is { } plot && points.All(p => IsNear(plot, p));
    }

    public bool StaysOn(IReadOnlyCollection<Vector3> points, IReadOnlyCollection<Vector3> published)
    {
        if (published.Count == 0) return FitsOnePlot(points);
        HashSet<int> occupied = [.. published.Select(PlotUnder).OfType<int>()];
        return points.All(p => PlotUnder(p) is { } plot
            ? occupied.Contains(plot)
            : occupied.Any(o => IsNear(o, p)) || published.Any(o => FlatDistance(o, p) <= (occupied.Count > 0 ? MarginOf(HouseSize.Small) : ReachOf(HouseSize.Small))));
    }

    public bool AllowsAuthor(IReadOnlyCollection<Vector3> points, IReadOnlyCollection<Vector3> published, bool isOtherCharacter = false)
        => IsAuthorAway(published, isOtherCharacter) && StaysOn(points, published);

    public bool IsAuthorAway(IReadOnlyCollection<Vector3> published, bool isOtherCharacter = false)
        => published.Count > 0 && (isOtherCharacter || published.Any(p => !IsWithinReach(p))) && (HomeOf(published) is not { } home || !Owned.Contains(home));

    private HouseSize SizeOf(int plot) => plot < Sizes.Count ? Sizes[plot] : HouseSize.Medium;

    private int? PlotUnder(Vector3 point)
        => StageNpcTransform.IsFinite(point)
            ? Enumerable.Range(0, Plots.Count).Where(plot => IsUnder(plot, point)).OrderBy(plot => DistanceTo(plot, point)).Select(plot => (int?)plot).FirstOrDefault()
            : null;

    private bool IsUnder(int plot, Vector3 point) => DistanceTo(plot, point) < MarginOf(SizeOf(plot));

    private bool IsNear(int plot, Vector3 point) => DistanceTo(plot, point) <= ReachOf(SizeOf(plot));

    private int? NearestTo(Vector3 point)
        => StageNpcTransform.IsFinite(point) && Plots.Count > 0
            ? Enumerable.Range(0, Plots.Count).MinBy(plot => EdgeDistanceTo(plot, point))
            : null;

    private float EdgeDistanceTo(int plot, Vector3 point) => DistanceTo(plot, point) - MarginOf(SizeOf(plot));

    private float DistanceTo(int plot, Vector3 point) => FlatDistance(Plots[plot], point);

    private static float FlatDistance(Vector3 left, Vector3 right) => Vector2.Distance(new Vector2(left.X, left.Z), new Vector2(right.X, right.Z));
}
