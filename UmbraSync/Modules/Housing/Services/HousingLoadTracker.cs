using System.Runtime.InteropServices;
using UmbraSync.WebAPI.Files.Models;

namespace UmbraSync.Modules.Housing.Services;

public enum HousingLoadPhase
{
    None,
    Fetching,
    CheckingFiles,
    Downloading,
    Placing,
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct HousingLoadState(HousingLoadPhase Phase, int Done, int Total, long BytesDone, long BytesTotal, float Partial = 0f)
{
    public static HousingLoadState Idle { get; } = new(HousingLoadPhase.None, 0, 0, 0, 0);

    public bool Outdoor { get; init; }

    public float? Fraction
    {
        get
        {
            if (BytesTotal > 0) return Math.Clamp(BytesDone / (float)BytesTotal, 0f, 1f);
            return Total > 0 ? Math.Clamp((Done + Partial) / Total, 0f, 1f) : null;
        }
    }
}

public sealed class HousingLoadTracker
{
    private readonly Lock _lock = new();
    private readonly List<Operation> _operations = new();
    private long _endedAt = long.MinValue / 2;

    public CompletionSignal Completed { get; } = new();
    public bool CompletedOutdoor { get; private set; }

    public bool IsActive => Current.Phase != HousingLoadPhase.None;
    public long EndedAt => Interlocked.Read(ref _endedAt);

    public HousingLoadState Current
    {
        get
        {
            lock (_lock)
            {
                var current = HousingLoadState.Idle;
                foreach (var operation in _operations)
                {
                    var state = operation.State;
                    if (state.Phase >= current.Phase) current = state;
                }
                return current;
            }
        }
    }

    public Operation Begin(HousingLoadPhase phase, int total = 0, bool outdoor = false)
    {
        var operation = new Operation(this, outdoor);
        operation.Enter(phase, total);
        lock (_lock) _operations.Add(operation);
        Completed.Reset();
        return operation;
    }

    private void Complete(Operation operation)
    {
        lock (_lock)
        {
            if (!_operations.Remove(operation) || _operations.Count > 0) return;
            Interlocked.Exchange(ref _endedAt, Environment.TickCount64);
            CompletedOutdoor = operation.State.Outdoor;
            Completed.Raise(Environment.TickCount64);
        }
    }

    private void End(Operation operation)
    {
        lock (_lock)
        {
            if (_operations.Remove(operation)) Interlocked.Exchange(ref _endedAt, Environment.TickCount64);
        }
    }

    public sealed class Operation(HousingLoadTracker owner, bool outdoor) : IDisposable
    {
        private readonly Lock _stateLock = new();
        private readonly List<Item> _items = new();
        private HousingLoadPhase _phase;
        private int _done;
        private int _total;
        private FileDownloadStatus? _download;

        internal HousingLoadState State
        {
            get
            {
                lock (_stateLock)
                {
                    var state = _download is { } download
                        ? new HousingLoadState(_phase, download.TransferredFiles, download.TotalFiles, download.TransferredBytes, download.TotalBytes)
                        : new HousingLoadState(_phase, _done, _total, 0, 0, _items.Sum(i => i.Fraction));
                    return state with { Outdoor = outdoor };
                }
            }
        }

        public void Enter(HousingLoadPhase phase, int total = 0)
        {
            lock (_stateLock)
            {
                _phase = phase;
                _done = 0;
                _total = total;
                _download = null;
                _items.Clear();
            }
        }

        public void EnterDownload(FileDownloadStatus status)
        {
            lock (_stateLock)
            {
                _phase = HousingLoadPhase.Downloading;
                _done = 0;
                _total = 0;
                _download = status;
            }
        }

        public void Step()
        {
            lock (_stateLock) _done++;
        }

        public Item BeginItem()
        {
            var item = new Item(this);
            lock (_stateLock) _items.Add(item);
            return item;
        }

        public void Complete() => owner.Complete(this);

        public void Dispose() => owner.End(this);

        public sealed class Item(Operation operation) : IDisposable
        {
            internal float Fraction { get; private set; }

            public void Reach(float fraction)
            {
                lock (operation._stateLock) Fraction = Math.Clamp(fraction, Fraction, 1f);
            }

            public void Dispose()
            {
                lock (operation._stateLock)
                {
                    if (operation._items.Remove(this)) operation._done++;
                }
            }
        }
    }
}
