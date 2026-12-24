using UmbraSync.API.Dto.CharaData;
using UmbraSync.Services;

namespace UmbraSync.Modules.Housing.Services;

public static class LocalSharePolicy
{
    public static T? Select<T>(IEnumerable<T> enabled, T? chosen, Func<T, bool> isAccepted, Func<T, DateTime> createdUtc)
        where T : class
        => chosen != null && isAccepted(chosen) ? chosen : enabled.Where(isAccepted).MaxBy(createdUtc);

    public static bool ReplacesShared(IEnumerable<HousingNpcScenario> shown, Guid shareId)
        => shown.Any(s => s.LinkedShareIsDelegated && Guid.TryParseExact(s.LinkedShareId, "N", out Guid linked) && linked == shareId);

    public static bool IsRevoked(HousingNpcScenario copy, IReadOnlySet<string> stillGranted, string scope)
        => string.Equals(copy.LinkedShareScope, scope, StringComparison.Ordinal) && !stillGranted.Contains(copy.LinkedShareId);

    public static LocationInfo? PublishAddress(LocationInfo location)
        => OutdoorAreas.IsOutdoor(location) ? OutdoorAreas.Normalize(location) : location;

    public static bool CanHoldFurniture(LocationInfo location)
        => !OutdoorAreas.IsOutdoor(location) || OutdoorAreas.IsResidential(location);
}
