namespace UmbraSync.Modules.Discovery.Services;

public sealed record PendingEntry(string DisplayName, DateTime ReceivedAtUtc);

public sealed record PairRequest(string Uid, DateTime ReceivedAtUtc, int Count = 1)
{
    public bool IsGroup => Count > 1;
}

public sealed class PairRequestQueue
{
    private const long PauseMs = 500;

    private PairRequest? _current;
    private DateTime _seenUpTo;
    private long _resumeAtMs;

    public PairRequest? FindCurrent(IEnumerable<KeyValuePair<string, PendingEntry>> pending, bool isListShown, long nowMs)
    {
        var next = FindLatest(pending);
        if (next != null && next.ReceivedAtUtc <= _seenUpTo) next = null;
        if (next != null && isListShown)
        {
            _seenUpTo = next.ReceivedAtUtc;
            next = null;
        }

        if (_current != null && !CanTurnInto(_current, next)) Close(nowMs);
        if (_current != null || nowMs >= _resumeAtMs) _current = next;
        return _current;
    }

    public void Leave(long nowMs)
    {
        if (_current == null) return;
        _seenUpTo = _current.ReceivedAtUtc;
        Close(nowMs);
    }

    private void Close(long nowMs)
    {
        _current = null;
        _resumeAtMs = nowMs + PauseMs;
    }

    private static bool CanTurnInto(PairRequest current, PairRequest? next)
        => next != null && (next.IsGroup || string.Equals(next.Uid, current.Uid, StringComparison.Ordinal));

    private static PairRequest? FindLatest(IEnumerable<KeyValuePair<string, PendingEntry>> pending)
    {
        PairRequest? latest = null;
        int count = 0;
        foreach (var (uid, entry) in pending)
        {
            count++;
            if (latest == null || entry.ReceivedAtUtc > latest.ReceivedAtUtc) latest = new PairRequest(uid, entry.ReceivedAtUtc);
        }
        return latest != null && count > 1 ? new PairRequest(string.Empty, latest.ReceivedAtUtc, count) : latest;
    }
}
