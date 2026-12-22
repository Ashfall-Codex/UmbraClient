using System.Diagnostics.CodeAnalysis;

namespace UmbraSync.Modules.Housing.Services;

[SuppressMessage("Major Bug", "S2930", Justification = "Des opérations en vol gardent le jeton ; ces sources n'ont ni minuterie ni WaitHandle à libérer.")]
public sealed class HousingVisitScope
{
    private readonly Lock _lock = new();
    private CancellationTokenSource _cts = new();
    private bool _stopped;

    public CancellationToken Token
    {
        get
        {
            lock (_lock) return _cts.Token;
        }
    }

    public CancellationToken Renew()
    {
        lock (_lock)
        {
            if (_stopped) return _cts.Token;
            _ = _cts.CancelAsync();
            _cts = new CancellationTokenSource();
            return _cts.Token;
        }
    }

    public CancellationToken EnsureActive()
    {
        lock (_lock)
        {
            if (!_stopped && _cts.IsCancellationRequested) _cts = new CancellationTokenSource();
            return _cts.Token;
        }
    }

    public void Cancel()
    {
        lock (_lock) _ = _cts.CancelAsync();
    }

    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            _ = _cts.CancelAsync();
        }
    }
}
