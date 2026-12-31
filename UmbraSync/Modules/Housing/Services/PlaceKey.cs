using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.DecorCatalog;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Services;

namespace UmbraSync.Modules.Housing.Services;

[StructLayout(LayoutKind.Auto)]
public readonly record struct DecorAddress(int Territory, int World, int Ward, int Division)
{
    public static readonly DecorAddress Unknown = new(int.MaxValue, 0, 0, 0);

    public bool IsResidential => Ward > 0;

    public static DecorAddress At(StageLocationDto location) => At(location.TerritoryId, location.WorldId, location.WardId, location.DivisionId);

    public static DecorAddress At(LocationInfo location) => At(location.TerritoryId, location.ServerId, (int)location.WardId, (int)location.DivisionId);

    public bool Holds(DecorCatalogEntryDto decor)
        => decor.Territory == Territory
            && (!IsResidential || (decor.AnchorWorld == World && decor.AnchorWard == Ward && decor.AnchorDivision == Division));

    private static DecorAddress At(uint territory, uint world, int ward, int division)
    {
        if (territory == 0) return Unknown;
        return ward > 0 ? new DecorAddress((int)territory, (int)world, ward, Math.Max(0, division)) : new DecorAddress((int)territory, 0, 0, 0);
    }
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct PlaceKey(PlaceKind Kind, uint World, uint District, int Ward, int Division, int House, int Room)
{
    private const int LastPlot = 60;
    private const int PlotsPerDivision = 30;
    private const int ApartmentHouse = 101;
    private const int Subdivision = 2;
    private const int StageUnset = -1;

    public static PlaceKey? From(LocationInfo location)
    {
        if (location.HouseId == 0) return OutdoorArea(location) is { } area ? Outdoor(area.ServerId, area.TerritoryId, (int)area.WardId, (int)area.DivisionId, 0, 0) : null;
        if (location.ServerId == 0) return null;
        return Indoor(location.ServerId, location.TerritoryId, (int)location.WardId, (int)location.DivisionId, (int)location.HouseId, (int)location.RoomId);
    }

    public static PlaceKey? From(StageLocationDto location)
    {
        if (location.WorldId == 0) return null;
        if (IsIndoor(location))
        {
            int house = location.HouseId == 0 ? ApartmentHouse : PlotOf(location.HouseId, location.DivisionId);
            return Indoor(location.WorldId, location.TerritoryId, location.WardId, location.DivisionId, house, location.RoomId);
        }
        return Outdoor(location.WorldId, location.TerritoryId, location.WardId, location.DivisionId, location.HouseId, location.RoomId);
    }

    public static PlaceKey? From(HousingNpcScenario scene)
        => From(new LocationInfo
        {
            ServerId = scene.ServerId,
            TerritoryId = scene.TerritoryId,
            WardId = scene.WardId,
            DivisionId = scene.DivisionId,
            HouseId = scene.HouseId,
            RoomId = scene.RoomId,
        });

    public static PlaceKey? From(PlaceEntryDto place)
    {
        var stage = place.StageLocation is { } located ? From(located) : null;
        var location = From(place.Location);
        if (place.Kind == PlaceKind.Outdoor) return stage ?? (location is { Kind: PlaceKind.Outdoor } ? location : null);
        return location is { Kind: PlaceKind.Indoor } ? location : stage;
    }

    public static LocationInfo? OutdoorArea(LocationInfo location) => OutdoorAreas.Normalize(location);

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Kind}:{World}:{District}:{Ward}:{Division}:{House}:{Room}");

    public PlaceKey Area => Kind == PlaceKind.Outdoor ? this with { House = 0, Room = 0 } : this;

    public bool IsResidential => Ward > 0;

    public static bool IsIndoor(StageLocationDto location) => location.HouseId >= 0 && location.RoomId >= 0;

    public bool Holds(DecorCatalogEntryDto decor)
        => Kind == PlaceKind.Outdoor && new DecorAddress((int)District, (int)World, Ward, Division).Holds(decor);

    public static bool CanUpdateFrom(DecorCatalogEntryDto decor, StageLocationDto? location)
        => decor.Territory == 0 || (location is { } here && here.TerritoryId == decor.Territory
            && (decor.AnchorWard == 0 || (here.WorldId == decor.AnchorWorld && here.WardId == decor.AnchorWard && here.DivisionId == decor.AnchorDivision)));

    public bool IsSubdivision => Division == Subdivision;

    public int OutdoorPlot => Kind == PlaceKind.Outdoor && House > 0 ? PlotOf(House, Division) : 0;

    private static int PlotOf(int house, int division)
        => house + (division == Subdivision && house <= PlotsPerDivision ? PlotsPerDivision : 0);

    public bool IsApartment => Kind == PlaceKind.Indoor && House > LastPlot;

    public Guid ToLegacyPlaceId(string uid)
    {
        string source = string.Create(CultureInfo.InvariantCulture,
            $"umbra-place|{uid}|{(int)Kind}|{World}|{District}|{Legacy(Ward)}|{Legacy(Division)}|{Legacy(House)}|{Legacy(Room)}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(source)).AsSpan(0, 16));
    }

    private int Legacy(int value) => Kind == PlaceKind.Outdoor && value == 0 ? StageUnset : value;

    private static PlaceKey Outdoor(uint world, uint territory, int ward, int division, int house, int room)
        => new(PlaceKind.Outdoor, world, territory, Math.Max(0, ward), ward > 0 ? Math.Max(0, division) : 0, Math.Max(0, house), Math.Max(0, room));

    private static PlaceKey Indoor(uint world, uint territory, int ward, int division, int house, int room)
        => house <= LastPlot
            ? new PlaceKey(PlaceKind.Indoor, world, HousingDistricts.OutdoorTerritoryOf(territory), ward, 0, house, room)
            : new PlaceKey(PlaceKind.Indoor, world, HousingDistricts.OutdoorTerritoryOf(territory), ward, division, ApartmentHouse, room);
}
