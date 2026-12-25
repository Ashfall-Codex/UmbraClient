namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingLoads
{
    private const long PresenceMs = 250;

    private long _loadShownAt = -PresenceMs;
    private long _hubShownAt = -PresenceMs;

    public HousingLoadTracker Npc { get; } = new();
    public HousingLoadTracker Decor { get; } = new();
    public HousingLoadTracker Stage { get; } = new();

    public void MarkLoadShown(long nowMs) => Interlocked.Exchange(ref _loadShownAt, nowMs);

    public void MarkHubShown(long nowMs) => Interlocked.Exchange(ref _hubShownAt, nowMs);

    public bool IsLoadShown(long nowMs) => nowMs - Interlocked.Read(ref _loadShownAt) < PresenceMs;

    public bool IsHubShown(long nowMs) => nowMs - Interlocked.Read(ref _hubShownAt) < PresenceMs;
}
