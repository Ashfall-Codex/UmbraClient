using UmbraSync.Services;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingContentCache(HousingContentStore? store = null, string kind = "")
{
    public const int Capacity = 8;
    public const int FilesFreshnessSeconds = 60;

    private readonly Lock _lock = new();
    private readonly LinkedList<Entry> _entries = new();
    private int _generation = store?.Generation ?? 0;

    public sealed class Entry(Guid shareId, int contentRevision, DateTime modifiedUtc, byte[] content)
    {
        private IReadOnlyDictionary<string, string>? _files;
        private DateTime _filesCheckedUtc;

        public Guid ShareId { get; } = shareId;
        public int ContentRevision { get; } = contentRevision;
        public DateTime ModifiedUtc { get; } = modifiedUtc;
        public byte[] Content { get; } = content;

        public IReadOnlyDictionary<string, string>? GetFreshFiles(DateTime nowUtc)
            => _files != null && nowUtc - _filesCheckedUtc < TimeSpan.FromSeconds(FilesFreshnessSeconds) ? _files : null;

        public void SetFiles(IReadOnlyDictionary<string, string> files, DateTime nowUtc)
        {
            _filesCheckedUtc = nowUtc;
            _files = files;
        }
    }

    public Entry? Find(Guid shareId, int contentRevision, DateTime modifiedUtc)
    {
        lock (_lock)
        {
            if (store != null && _generation != store.Generation)
            {
                _generation = store.Generation;
                _entries.Clear();
            }

            if (FindNode(shareId) is { } node)
            {
                _entries.Remove(node);
                if (node.Value.ContentRevision == contentRevision && node.Value.ModifiedUtc == modifiedUtc)
                {
                    _entries.AddFirst(node);
                    return node.Value;
                }
            }
        }

        return store?.Read(kind, shareId, contentRevision, modifiedUtc) is { } content
            ? Keep(new Entry(shareId, contentRevision, modifiedUtc, content))
            : null;
    }

    public Entry Store(Guid shareId, int contentRevision, DateTime modifiedUtc, byte[] content)
    {
        store?.Write(kind, shareId, contentRevision, modifiedUtc, content);
        return Keep(new Entry(shareId, contentRevision, modifiedUtc, content));
    }

    private Entry Keep(Entry entry)
    {
        lock (_lock)
        {
            if (FindNode(entry.ShareId) is { } existing) _entries.Remove(existing);
            _entries.AddFirst(entry);
            while (_entries.Count > Capacity) _entries.RemoveLast();
        }
        return entry;
    }

    public void Remove(Guid shareId)
    {
        lock (_lock)
        {
            if (FindNode(shareId) is { } existing) _entries.Remove(existing);
        }
        store?.Remove(kind, shareId);
    }

    private LinkedListNode<Entry>? FindNode(Guid shareId)
    {
        for (var node = _entries.First; node != null; node = node.Next)
        {
            if (node.Value.ShareId == shareId) return node;
        }
        return null;
    }
}
