using UmbraSync.API.Dto.CharaData;
using UmbraSync.Services;

namespace UmbraSync.Modules.Housing.Services;

public static class FurnitureRetentionPolicy
{
    private static readonly TimeSpan ShortDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DistrictReloadDelay = TimeSpan.FromMinutes(10);

    public static TimeSpan AfterLeaving(LocationInfo applied, bool needsReload)
        => needsReload && OutdoorAreas.IsOutdoor(applied) ? DistrictReloadDelay : ShortDelay;

    public static bool CanStayAt(LocationInfo applied, LocationInfo here)
        => OutdoorAreas.IsOutdoor(applied) != OutdoorAreas.IsOutdoor(here);

    public static bool WaitsForReturn(LocationInfo applied, LocationInfo here, bool needsReload)
        => needsReload && !OutdoorAreas.IsOutdoor(applied) && OutdoorAreas.IsOutdoor(here);
}
