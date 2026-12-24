using System.Runtime.InteropServices;
using UmbraSync.API.Dto.CharaData;

namespace UmbraSync.Modules.Housing.Services;

[StructLayout(LayoutKind.Auto)]
public readonly record struct ShareChoice<T>(T Share, LocationInfo Location, CancellationToken Token) where T : class;

public sealed class LocalShareOffers<T>(Func<T, Guid> idOf) where T : class
{
    private readonly Lock _lock = new();
    private readonly HousingVisitScope _stay = new();
    private IReadOnlyList<T> _available = [];
    private LocationInfo _location;
    private Guid? _chosen;

    public IReadOnlyList<T> Available => Volatile.Read(ref _available);

    public void Offer(LocationInfo location, IReadOnlyList<T> shares, CancellationToken visit)
    {
        lock (_lock)
        {
            visit.ThrowIfCancellationRequested();
            if (_location != location) _chosen = null;
            _location = location;
            _stay.EnsureActive();
            Volatile.Write(ref _available, shares);
        }
    }

    public ShareChoice<T>? Choose(Guid shareId)
    {
        lock (_lock)
        {
            if (Find(shareId) is not { } share) return null;
            _chosen = shareId;
            return new ShareChoice<T>(share, _location, _stay.Token);
        }
    }

    public T? Chosen
    {
        get
        {
            lock (_lock) return _chosen is { } id ? Find(id) : null;
        }
    }

    public void Forget(Guid shareId)
    {
        lock (_lock)
        {
            if (_chosen == shareId) _chosen = null;
        }
    }

    public void ForgetChoice()
    {
        lock (_lock) _chosen = null;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _stay.Cancel();
            _location = default;
            _chosen = null;
            Volatile.Write(ref _available, []);
        }
    }

    private T? Find(Guid shareId) => _available.FirstOrDefault(s => idOf(s) == shareId);
}
