using System.Numerics;

namespace UmbraSync.Modules.Housing.Services;

public enum GroundRefusal
{
    None,
    TooFar,
    Neighbour,
}

public sealed record GroundProblem(string Message, bool CanOverride = false);

public sealed record GroundElement(string Name, IReadOnlyList<Vector3> Points);

public sealed record HousingGround(IReadOnlyList<Vector3> Plots, IReadOnlySet<int> Owned)
{
    public const float Reach = 200f;
    public const float NeighbourMargin = 20f;

    public bool IsWithinReach(Vector3 point) => RefusalOf(point) != GroundRefusal.TooFar;

    public bool IsOwnSide(Vector3 point) => NearestTo(point) is { } plot && Owned.Contains(plot) && DistanceTo(plot, point) <= Reach;

    public GroundRefusal RefusalOf(Vector3 point)
    {
        if (NearestTo(point) is not { } nearest) return GroundRefusal.TooFar;
        if (!Owned.Any(plot => plot >= 0 && plot < Plots.Count && DistanceTo(plot, point) <= Reach)) return GroundRefusal.TooFar;
        return !Owned.Contains(nearest) && DistanceTo(nearest, point) < NeighbourMargin ? GroundRefusal.Neighbour : GroundRefusal.None;
    }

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
            : occupied.Count > 0 ? occupied.Any(o => IsNear(o, p)) : published.Any(o => FlatDistance(o, p) <= Reach));
    }

    private int? PlotUnder(Vector3 point) => NearestTo(point) is { } plot && DistanceTo(plot, point) < NeighbourMargin ? plot : null;

    private bool IsNear(int plot, Vector3 point) => DistanceTo(plot, point) <= Reach;

    private int? NearestTo(Vector3 point)
        => StageNpcTransform.IsFinite(point) && HousingShareSpots.PlotAt(Plots, point) is >= 0 and var nearest ? nearest : null;

    private float DistanceTo(int plot, Vector3 point) => FlatDistance(Plots[plot], point);

    private static float FlatDistance(Vector3 left, Vector3 right) => Vector2.Distance(new Vector2(left.X, left.Z), new Vector2(right.X, right.Z));
}
