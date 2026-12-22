namespace UmbraSync.Modules.Housing.Services;

public sealed class CompletionSignal
{
    public const long LifetimeMs = 1000;

    private readonly Lock _lock = new();
    private long? _raisedAt;

    public void Raise(long nowMs)
    {
        lock (_lock) _raisedAt = nowMs;
    }

    public void Reset()
    {
        lock (_lock) _raisedAt = null;
    }

    public bool TryConsume(long nowMs)
    {
        lock (_lock)
        {
            bool fresh = _raisedAt is { } raisedAt && nowMs - raisedAt < LifetimeMs;
            _raisedAt = null;
            return fresh;
        }
    }
}
