using System.Runtime.InteropServices;

namespace UmbraSync.Modules.Housing.Services;

public enum HousingLoadKind
{
    Furniture,
    Npc,
    Decor,
    Stage,
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct HousingLoadView(HousingLoadState State, HousingLoadKind Lead, bool Combined, bool DecorOnly, bool HasStage, bool Outdoor, float? Fraction, bool Completed);

public sealed class HousingLoadSession
{
    public const long LingerMs = 1000;
    public const long GapMs = 300;

    private readonly Part[] _parts;
    private float _peak;
    private long _lastActivity;
    private bool _announce;

    public HousingLoadSession(HousingLoadTracker furniture, HousingLoadTracker npc, HousingLoadTracker decor, HousingLoadTracker stage)
    {
        _parts = [new Part(HousingLoadKind.Furniture, furniture), new Part(HousingLoadKind.Npc, npc),
            new Part(HousingLoadKind.Decor, decor), new Part(HousingLoadKind.Stage, stage)];
    }

    public bool IsLoading => Array.Exists(_parts, p => p.IsLoading);

    public void Reset()
    {
        foreach (var part in _parts) part.Leave();
        _peak = 0f;
        _announce = false;
    }

    public HousingLoadView? Update(long nowMs)
    {
        if (nowMs - _lastActivity > LingerMs) Reset();

        foreach (var part in _parts) _announce |= part.Refresh(nowMs);

        var lead = Array.FindAll(_parts, p => p.Active).MinBy(p => p.State.Phase);
        var joined = Array.FindAll(_parts, p => p.Joined);
        if (joined.Length == 0) _announce = false;
        if (lead == null && (!_announce || Array.Exists(_parts, p => p.Waiting || p.IsJustPlaced(nowMs)))) return null;

        _lastActivity = nowMs;
        bool combined = joined.Length > 1;
        bool decorOnly = Array.TrueForAll(joined, p => p.Kind is HousingLoadKind.Decor or HousingLoadKind.Stage);
        bool hasStage = Array.Exists(joined, p => p.Kind == HousingLoadKind.Stage);
        bool outdoor = Array.Exists(joined, p => p.Outdoor);
        if (lead == null)
        {
            _announce = false;
            _peak = 0f;
            return new HousingLoadView(HousingLoadState.Idle, joined[0].Kind, combined, decorOnly, hasStage, outdoor, 1f, Completed: true);
        }

        _peak = combined ? MathF.Max(_peak, joined.Average(p => p.Progress)) : 0f;
        float? fraction = combined ? _peak : lead.State.Fraction;
        return new HousingLoadView(lead.State, lead.Kind, combined, decorOnly, hasStage, outdoor, fraction > 0f ? fraction : null, Completed: false);
    }

    private sealed class Part(HousingLoadKind kind, HousingLoadTracker tracker)
    {
        private bool _done;
        private long _doneAt;
        private long _lastSeen;

        public HousingLoadKind Kind { get; } = kind;
        public HousingLoadState State { get; private set; } = HousingLoadState.Idle;
        public bool Joined { get; private set; }
        public bool Outdoor { get; private set; }
        public float Progress { get; private set; }
        public bool Active => State.Phase != HousingLoadPhase.None;
        public bool Waiting => Joined && !_done && !Active;
        public bool IsLoading => tracker.Current.Phase != HousingLoadPhase.None;

        public bool IsJustPlaced(long nowMs) => _done && Kind == HousingLoadKind.Stage && nowMs - _doneAt <= GapMs;

        public void Leave()
        {
            State = HousingLoadState.Idle;
            Joined = false;
            Outdoor = false;
            Progress = 0f;
            _done = false;
        }

        public bool Refresh(long nowMs)
        {
            State = tracker.Current;
            if (Active)
            {
                if (_done) Progress = 0f;
                _done = false;
                Joined = true;
                Outdoor = State.Outdoor;
                Progress = MathF.Max(Progress, OverallProgress(State));
                _lastSeen = nowMs;
                return false;
            }

            if (tracker.Completed.TryConsume(nowMs))
            {
                Joined = true;
                Outdoor = tracker.CompletedOutdoor;
                Progress = 1f;
                _done = true;
                _doneAt = nowMs;
                return true;
            }

            if (Waiting && nowMs - _lastSeen > GapMs) Leave();
            return false;
        }

        private static float OverallProgress(HousingLoadState state)
        {
            float fraction = state.Fraction ?? 0f;
            return state.Phase switch
            {
                HousingLoadPhase.CheckingFiles => 0.05f + 0.15f * fraction,
                HousingLoadPhase.Downloading => 0.2f + 0.5f * fraction,
                HousingLoadPhase.Placing => 0.7f + 0.3f * fraction,
                _ => 0f,
            };
        }
    }
}
