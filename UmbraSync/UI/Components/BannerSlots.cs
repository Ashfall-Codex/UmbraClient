using System.Runtime.InteropServices;

namespace UmbraSync.UI.Components;

public enum BannerLane
{
    Places,
    Publishing,
    Updates,
    PairRequests,
    PairNotes,
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct BannerColumn(float FirstTop, float Bottom, float Spacing, float ScreenTop = 0f);

public sealed class BannerSlots
{
    private const float Tolerance = 0.5f;

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Placed(float Offset, float Height, int Frame)
    {
        public float End => Offset + Height;
        public bool Touches(float offset, float height, float spacing) => offset < End + spacing && Offset < offset + height + spacing;
        public bool IsShown(int frame) => frame - Frame <= 1;
        public bool Fits(float height, BannerColumn column)
            => MathF.Abs(Height - height) < Tolerance && column.FirstTop + End <= column.Bottom + Tolerance && column.FirstTop + Offset >= column.ScreenTop - Tolerance;
    }

    private readonly Dictionary<BannerLane, Placed> _placed = [];

    public float Place(BannerLane lane, int frame, float height, BannerColumn column)
    {
        float offset = _placed.TryGetValue(lane, out var own) && own.IsShown(frame) && own.Fits(height, column) ? own.Offset : FindOffset(lane, frame, height, column);
        _placed[lane] = new Placed(offset, height, frame);
        return column.FirstTop + offset;
    }

    public void Move(BannerLane from, BannerLane to, int frame)
    {
        if (_placed.TryGetValue(to, out var taken) && taken.IsShown(frame)) return;
        if (_placed.Remove(from, out var moved)) _placed[to] = moved;
    }

    private float FindOffset(BannerLane lane, int frame, float height, BannerColumn column)
    {
        var others = _placed.Where(other => other.Key != lane && other.Value.IsShown(frame)).Select(other => other.Value).OrderBy(other => other.Offset).ToList();

        float offset = 0f;
        foreach (var other in others)
        {
            if (other.Touches(offset, height, column.Spacing)) offset = other.End + column.Spacing;
        }
        if (column.FirstTop + offset + height <= column.Bottom) return offset;

        offset = -column.Spacing - height;
        foreach (var other in Enumerable.Reverse(others))
        {
            if (other.Touches(offset, height, column.Spacing)) offset = other.Offset - column.Spacing - height;
        }
        return MathF.Max(offset, column.ScreenTop - column.FirstTop);
    }
}
