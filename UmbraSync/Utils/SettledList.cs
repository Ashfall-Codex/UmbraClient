namespace UmbraSync.Utils;

public sealed class SettledList
{
    private const long PauseMs = 500;

    private List<string> _listed = [];
    private long _changedAtMs = -PauseMs;

    public bool IsSettled(List<string> ids, long nowMs)
    {
        if (!ids.SequenceEqual(_listed, StringComparer.Ordinal))
        {
            _listed = ids;
            _changedAtMs = nowMs;
        }
        return nowMs - _changedAtMs >= PauseMs;
    }
}
