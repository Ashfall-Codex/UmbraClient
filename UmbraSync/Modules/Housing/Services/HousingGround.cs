using System.Numerics;

namespace UmbraSync.Modules.Housing.Services;

public sealed record HousingGround(IReadOnlyList<Vector3> Plots, IReadOnlySet<int> Owned)
{
    public const float Reach = 150f;

    public bool Allows(Vector3 point) => PlotOf(point) is { } plot && Owned.Contains(plot);

    public bool FitsOnePlot(IEnumerable<Vector3> points)
    {
        int?[] plots = [.. points.Select(PlotOf).Distinct()];
        return plots.Length == 0 || plots is [not null];
    }

    public bool StaysOn(IReadOnlyCollection<Vector3> points, IEnumerable<Vector3> published)
    {
        HashSet<int> plots = [.. published.Select(PlotOf).OfType<int>()];
        return plots.Count == 0 ? FitsOnePlot(points) : points.All(p => PlotOf(p) is { } plot && plots.Contains(plot));
    }

    private int? PlotOf(Vector3 point)
    {
        if (!StageNpcTransform.IsFinite(point)) return null;
        int nearest = HousingShareSpots.PlotAt(Plots, point);
        if (nearest < 0) return null;
        float distance = Vector2.Distance(new Vector2(Plots[nearest].X, Plots[nearest].Z), new Vector2(point.X, point.Z));
        return distance <= Reach ? nearest : null;
    }
}
