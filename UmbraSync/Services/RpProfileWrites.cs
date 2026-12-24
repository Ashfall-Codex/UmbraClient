namespace UmbraSync.Services;

public sealed class RpProfileWrites
{
    private readonly Lock _gate = new();
    private readonly List<RpProfileDraft> _unconfirmed = [];
    private bool _uncertain;

    public bool HasUncertainWrite
    {
        get
        {
            lock (_gate) return _uncertain;
        }
    }

    public IReadOnlyList<RpProfileDraft> Begin(RpProfileDraft draft)
    {
        lock (_gate)
        {
            RpProfileDraft[] earlier = [.. _unconfirmed];
            _unconfirmed.Add(draft);
            return earlier;
        }
    }

    public void Confirm(RpProfileDraft draft)
    {
        lock (_gate)
        {
            int index = IndexOf(draft);
            if (index < 0) return;
            _unconfirmed.RemoveRange(0, index + 1);
            _uncertain = false;
        }
    }

    public void Fail(RpProfileDraft draft, bool sent)
    {
        lock (_gate)
        {
            int index = IndexOf(draft);
            if (index < 0) return;
            if (sent) _uncertain = true;
            else _unconfirmed.RemoveAt(index);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _unconfirmed.Clear();
            _uncertain = false;
        }
    }

    private int IndexOf(RpProfileDraft draft) => _unconfirmed.FindIndex(d => ReferenceEquals(d, draft));
}
