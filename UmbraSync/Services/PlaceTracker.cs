using UmbraSync.API.Dto.CharaData;

namespace UmbraSync.Services;

public sealed class PlaceTracker(int settleDelayMs)
{
    private long? _enteredAt;
    private bool _reloading;

    public LocationInfo? Current { get; private set; }

    public bool Leave(LocationInfo? area)
    {
        if (Current == null || Current == area) return false;
        Current = null;
        _enteredAt = null;
        _reloading = false;
        return true;
    }

    public bool Enter(LocationInfo? area, long nowMs)
    {
        if (area == null || Current == area) return false;
        Current = area;
        _enteredAt = nowMs;
        _reloading = false;
        return true;
    }

    public void Reload(long nowMs)
    {
        if (Current == null || (_enteredAt != null && !_reloading)) return;
        _reloading = true;
        _enteredAt = nowMs;
    }

    public bool Settle(long nowMs, bool zoning)
    {
        if (zoning || _enteredAt is not { } enteredAt || nowMs - enteredAt < settleDelayMs) return false;
        _enteredAt = null;
        _reloading = false;
        return true;
    }
}
