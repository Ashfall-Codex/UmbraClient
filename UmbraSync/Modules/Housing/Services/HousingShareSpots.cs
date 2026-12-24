using MessagePack;
using System.Numerics;

namespace UmbraSync.Modules.Housing.Services;

public static class HousingShareSpots
{
    private const int Axes = 3;
    private const int MaxSpots = 2048;
    private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);

    public static byte[] Write(IReadOnlyCollection<Vector3> spots)
        => spots.Count == 0 ? [] : MessagePackSerializer.Serialize(spots.SelectMany(s => new[] { s.X, s.Y, s.Z }).ToArray(), Options);

    public static IReadOnlyList<Vector3> Read(ReadOnlyMemory<byte> content)
    {
        if (content.IsEmpty) return [];
        try
        {
            float[] values = MessagePackSerializer.Deserialize<float[]>(content, Options) ?? [];
            return values.Length % Axes == 0 && values.Length <= MaxSpots * Axes
                ? ArrivalRange.Thin(values.Chunk(Axes).Select(v => new Vector3(v[0], v[1], v[2])))
                : [];
        }
        catch (MessagePackSerializationException)
        {
            return [];
        }
    }

    public static IReadOnlyList<Vector3> OnPlotOf(Vector3 owner, IReadOnlyList<Vector3> plots, IEnumerable<Vector3> furniture)
    {
        int plot = PlotAt(plots, owner);
        return ArrivalRange.Thin(furniture.Where(f => plot >= 0 && PlotAt(plots, f) == plot).Prepend(owner));
    }

    private static int PlotAt(IReadOnlyList<Vector3> plots, Vector3 point)
    {
        int nearest = -1;
        float shortest = float.MaxValue;
        for (int i = 0; i < plots.Count; i++)
        {
            float distance = Vector2.DistanceSquared(new Vector2(plots[i].X, plots[i].Z), new Vector2(point.X, point.Z));
            if (distance >= shortest) continue;
            shortest = distance;
            nearest = i;
        }
        return nearest;
    }
}
