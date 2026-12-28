namespace UmbraSync.Modules.Housing.Services;

public sealed class RepublishTracker
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, long> _edits = [];
    private readonly Dictionary<Guid, long> _published = [];
    private readonly Dictionary<string, long> _sourceEdits = new(StringComparer.OrdinalIgnoreCase);

    public bool IsPending(Guid id)
    {
        lock (_lock) return _edits.ContainsKey(id);
    }

    public long? EditedAt(Guid id)
    {
        lock (_lock) return _edits.TryGetValue(id, out long at) ? at : null;
    }

    public void Mark(IReadOnlyDictionary<string, string> sourceFiles, string path, long changedAt)
    {
        lock (_lock)
        {
            _sourceEdits[path] = Math.Max(changedAt, _sourceEdits.GetValueOrDefault(path, long.MinValue));
            foreach (var (idText, sourceFile) in sourceFiles.ToArray())
            {
                if (string.Equals(sourceFile, path, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(idText, out Guid id)
                    && changedAt > _published.GetValueOrDefault(id, long.MinValue))
                    _edits[id] = Math.Max(changedAt, _edits.GetValueOrDefault(id, long.MinValue));
            }
        }
    }

    public void MarkPublished(Guid id, string path, long startedAt)
    {
        lock (_lock)
        {
            _published[id] = startedAt;
            long lastEdit = _sourceEdits.GetValueOrDefault(path, long.MinValue);
            if (lastEdit > startedAt) _edits[id] = lastEdit;
            else _edits.Remove(id);
        }
    }

    public void Forget(Guid id)
    {
        lock (_lock)
        {
            _edits.Remove(id);
            _published.Remove(id);
        }
    }
}
