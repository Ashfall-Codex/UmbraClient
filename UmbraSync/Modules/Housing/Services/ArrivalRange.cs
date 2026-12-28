using System.Numerics;

namespace UmbraSync.Modules.Housing.Services;

public sealed class ArrivalRange
{
    private const float CellSize = 2f;
    private const int MaxSpots = 512;

    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, IReadOnlyList<Vector3>> _spots = [];
    private readonly Dictionary<Guid, int?> _homes = [];
    private readonly HashSet<Guid> _near = [];
    private HousingGround? _ground;
    private ArrivalReach _reach = ArrivalReach.Area;
    private Vector3? _position;

    public Vector3? Position
    {
        get
        {
            lock (_lock) return _position;
        }
    }

    public void Enter(ArrivalReach reach, HousingGround? ground = null)
    {
        lock (_lock)
        {
            _reach = reach;
            _ground = ground;
            _spots.Clear();
            _homes.Clear();
            _near.Clear();
            _position = null;
        }
    }

    public void Track(Guid id, IReadOnlyList<Vector3> points)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_spots.GetValueOrDefault(id), points)) _homes[id] = _ground?.HomeOf(points);
            _spots[id] = points;
            if (_position is { } position) Update(id, points, position);
        }
    }

    public bool Move(Vector3 position)
    {
        lock (_lock)
        {
            _position = position;
            bool changed = false;
            foreach (var (id, points) in _spots) changed |= Update(id, points, position);
            return changed;
        }
    }

    public bool IsNear(Guid id)
    {
        lock (_lock) return _near.Contains(id);
    }

    public bool IsTracked(Guid id)
    {
        lock (_lock) return _spots.ContainsKey(id);
    }

    public Vector3? CenterOf(Guid id)
    {
        lock (_lock) return StageSpots.CenterOf(_spots.GetValueOrDefault(id) ?? []);
    }

    public bool IsPlaceless(Guid id)
    {
        lock (_lock) return _spots.GetValueOrDefault(id) is { Count: 0 };
    }

    public bool IsLocated(Guid id)
    {
        lock (_lock) return _spots.GetValueOrDefault(id) is { Count: > 0 };
    }

    public bool IsWithinReach(Guid id)
    {
        lock (_lock) return _near.Contains(id) || _spots.GetValueOrDefault(id) is not { Count: > 0 };
    }

    public bool IsFar(Guid id)
    {
        lock (_lock) return _position != null && _spots.ContainsKey(id) && !_near.Contains(id);
    }

    public bool IsGone(Guid id)
    {
        lock (_lock)
        {
            return _position is { } position && !_near.Contains(id) && _spots.TryGetValue(id, out var points)
                && !points.Any(p => AreWithin(p, position, _reach.Together));
        }
    }

    public IReadOnlyList<Vector3> Around(IEnumerable<Guid> ids)
    {
        lock (_lock)
        {
            List<Vector3> points = [];
            if (_position is { } position) points.Add(position);
            foreach (var id in ids) points.AddRange(_spots.GetValueOrDefault(id) ?? []);
            return Thin(points);
        }
    }

    public bool IsSameSpot(Vector3 first, Vector3 second)
    {
        lock (_lock) return AreWithin(first, second, _reach.SameSpot) || (_ground?.HomeOf(first) is { } home && home == _ground.HomeOf(second));
    }

    public bool IsSameSpot(IEnumerable<Guid> ids, Vector3 point)
    {
        lock (_lock)
        {
            int? home = _ground?.HomeOf(point);
            return ids.Any(id => (home != null && _homes.GetValueOrDefault(id) == home) || _spots.GetValueOrDefault(id)?.Any(p => AreWithin(p, point, _reach.SameSpot)) == true);
        }
    }

    public IReadOnlySet<Guid> ReachedFrom(IReadOnlyList<Vector3> from, IReadOnlyCollection<Guid> ids)
        => ids.Where(id => !IsTracked(id)).Concat(NearTogether(ids, from)).ToHashSet();

    public IReadOnlySet<Guid> NearTogether(IEnumerable<Guid> ids, IReadOnlyList<Vector3>? from = null)
    {
        Dictionary<Guid, IReadOnlyList<Vector3>> spots;
        HashSet<Guid> reached;
        float together;
        lock (_lock)
        {
            together = _reach.Together;
            spots = ids.Distinct().Where(_spots.ContainsKey).ToDictionary(id => id, id => _spots[id]);
            reached = [.. spots.Keys.Where(id => from == null ? _near.Contains(id) : AreClose(spots[id], from, together))];
        }

        var frontier = new Queue<Guid>(reached);
        while (frontier.TryDequeue(out var id))
        {
            foreach (var other in spots.Keys.Where(o => !reached.Contains(o) && AreClose(spots[id], spots[o], together)).ToList())
            {
                reached.Add(other);
                frontier.Enqueue(other);
            }
        }
        return reached;
    }

    public static IReadOnlyList<Vector3> Thin(IEnumerable<Vector3> points)
    {
        List<Vector3> kept = [.. points.Where(StageNpcTransform.IsFinite)];
        float cell = CellSize;
        do
        {
            float size = cell;
            kept = [.. kept.DistinctBy(p => (MathF.Floor(p.X / size), MathF.Floor(p.Y / size), MathF.Floor(p.Z / size)))];
            cell *= 2f;
        }
        while (kept.Count > MaxSpots);
        return kept;
    }

    private static bool AreWithin(Vector3 first, Vector3 second, float distance) => Vector3.DistanceSquared(first, second) <= distance * distance;

    private static bool AreClose(IReadOnlyList<Vector3> first, IReadOnlyList<Vector3> second, float distance) => first.Any(a => second.Any(b => AreWithin(a, b, distance)));

    private bool Update(Guid id, IReadOnlyList<Vector3> points, Vector3 position)
    {
        float distance = _near.Contains(id) ? _reach.Leave : _reach.Enter;
        bool isNear = _ground != null && _homes.GetValueOrDefault(id) is { } home
            ? _ground.IsFreeFor(home, position, distance - _reach.Enter)
            : points.Any(p => AreWithin(p, position, distance));
        return isNear ? _near.Add(id) : _near.Remove(id);
    }
}
