using System.Runtime.InteropServices;

namespace UmbraSync.Modules.Housing.Services;

public sealed class PlaceTitlePlayback(long durationMs)
{
    private const long MaxFrameMs = 250;

    private long? _startedAt;
    private long? _cutAt;
    private long _drawnAt;
    private long _shownMs;

    public bool IsRunning => _startedAt != null;
    public bool HasBeenSeen => _shownMs >= Math.Min(PlaceTitleMotion.SeenMs, durationMs / 2);

    public PlaceTitleMotion? Advance(long nowMs, bool isInterrupted, bool isStill)
    {
        if (isInterrupted)
        {
            if (_startedAt == null) return null;
            Cut();
        }
        if (_startedAt == null) _startedAt = _drawnAt = nowMs;

        var motion = MotionAt(nowMs, isStill);
        if (motion != null)
        {
            _shownMs += Math.Min(nowMs - _drawnAt, MaxFrameMs);
            _drawnAt = nowMs;
        }
        return motion;
    }

    public void Cut()
    {
        if (_startedAt != null) _cutAt ??= _drawnAt;
    }

    public void Rewind()
    {
        _startedAt = null;
        _cutAt = null;
        _shownMs = 0;
    }

    public bool IsOver(long nowMs) => _startedAt != null && MotionAt(nowMs, isStill: true) == null;

    private PlaceTitleMotion? MotionAt(long nowMs, bool isStill)
        => _startedAt is { } started ? PlaceTitleMotion.At(nowMs - started, durationMs, _cutAt - started, isStill) : null;
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct PlaceTitleMotion(float Opacity, float Zoom)
{
    public const long SeenMs = 2500;
    public const long CutMs = 250;
    private const float FadeMs = 1000f;
    private const float FullOpacity = 238f / 255f;
    private const float MiddleZoom = 0.95f;
    private const float ZoomPerMs = 0.02f / 1000f;
    private const float MaxZoomTravel = 0.10f;

    public static PlaceTitleMotion? At(long elapsedMs, long durationMs, long? cutAtMs, bool isStill)
    {
        if (elapsedMs >= durationMs) return null;

        float opacity = OpacityAt(elapsedMs, durationMs);
        if (cutAtMs is { } cut)
        {
            long sinceCut = elapsedMs - cut;
            if (sinceCut >= CutMs) return null;
            opacity = MathF.Min(opacity, OpacityAt(cut, durationMs) * (1f - Math.Max(0, sinceCut) / (float)CutMs));
        }
        float zoomTravel = isStill ? 0f : MathF.Min(durationMs * ZoomPerMs, MaxZoomTravel);
        return new PlaceTitleMotion(opacity, MiddleZoom + zoomTravel * (Math.Max(0, elapsedMs) / (float)durationMs - 0.5f));
    }

    private static float OpacityAt(long elapsedMs, long durationMs)
        => FullOpacity * Math.Clamp(Math.Min(elapsedMs, durationMs - elapsedMs) / MathF.Min(FadeMs, durationMs / 4f), 0f, 1f);
}

public sealed class PlaceLoadWait
{
    public const long QuietMs = 3_000;
    public const long PendingMs = 30_000;

    private long _activeAt = -QuietMs;
    private long? _pendingSince;

    public void Touch(long atMs) => _activeAt = Math.Max(_activeAt, atMs);

    public bool IsWaiting(bool isLoading, bool isPending, long nowMs)
    {
        if (isLoading) Touch(nowMs);
        _pendingSince = isPending ? _pendingSince ?? nowMs : null;
        return nowMs - _pendingSince < PendingMs || nowMs - _activeAt < QuietMs;
    }
}

public sealed class PlaceTitleVisits
{
    public const long NewVisitMs = 10 * 60 * 1000;
    public const long AwayMs = 5_000;
    public const long PatienceMs = 3 * 60 * 1000;

    private readonly Dictionary<Guid, Visit> _visits = [];
    private PlaceKey? _area;

    private sealed class Visit
    {
        public bool IsNear { get; set; }
        public bool IsSeen { get; set; }
        public long ArrivedAt { get; set; }
        public long ForgottenAt { get; set; }
    }

    public void Follow(PlaceKey? area, IReadOnlyCollection<Guid> near, long nowMs)
    {
        bool hasMoved = area != null && area != _area;
        _area = area ?? _area;
        foreach (var (place, visit) in _visits)
        {
            if (near.Contains(place)) continue;
            if (visit.IsNear) visit.ForgottenAt = nowMs + NewVisitMs;
            if (hasMoved) visit.ForgottenAt = Math.Min(visit.ForgottenAt, nowMs + AwayMs);
            visit.IsNear = false;
        }

        foreach (var place in near)
        {
            if (!_visits.TryGetValue(place, out var visit) || (!visit.IsNear && nowMs > visit.ForgottenAt)) _visits[place] = visit = new Visit();
            if (!visit.IsNear) visit.ArrivedAt = nowMs;
            visit.IsNear = true;
        }
    }

    public bool IsExpected(Guid place, long nowMs)
        => _visits.GetValueOrDefault(place) is { IsNear: true, IsSeen: false } visit && nowMs - visit.ArrivedAt <= PatienceMs;

    public void Postpone(long nowMs)
    {
        foreach (var visit in _visits.Values.Where(v => v is { IsNear: true, IsSeen: false } && nowMs - v.ArrivedAt <= PatienceMs)) visit.ArrivedAt = nowMs;
    }

    public void MarkSeen(Guid place)
    {
        if (_visits.TryGetValue(place, out var visit)) visit.IsSeen = true;
    }

    public void Clear()
    {
        _visits.Clear();
        _area = null;
    }
}
