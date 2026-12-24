using UmbraSync.API.Dto.CharaData;

namespace UmbraSync.Services;

public static class OutdoorAreas
{
    public static LocationInfo? Normalize(LocationInfo location)
    {
        if (location.ServerId == 0 || location.TerritoryId == 0 || location.HouseId != 0) return null;
        if (IsInterior(location.TerritoryId)) return null;
        if (location.WardId == 0 && IsDistrict(location.TerritoryId)) return null;
        return new LocationInfo
        {
            ServerId = location.ServerId,
            TerritoryId = location.TerritoryId,
            WardId = location.WardId,
            DivisionId = location.WardId == 0 ? 0 : location.DivisionId,
        };
    }

    public static bool IsOutdoor(LocationInfo location) => location.HouseId == 0;

    public static bool IsResidential(LocationInfo location) => location is { HouseId: 0, WardId: > 0 };

    public static bool HasApproach(uint territoryId) => territoryId != 0 && !IsInterior(territoryId);

    private static bool IsInterior(uint territoryId) => HousingDistricts.OutdoorTerritoryOf(territoryId) != territoryId;

    private static bool IsDistrict(uint territoryId) => territoryId is 339 or 340 or 341 or 641 or 979;
}
