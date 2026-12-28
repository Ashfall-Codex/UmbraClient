namespace UmbraSync.Services;

public enum HouseSize : byte
{
    Small,
    Medium,
    Large,
}

public static class HousingDistricts
{
    public static uint OutdoorTerritoryOf(uint territoryId) => territoryId switch
    {
        282 or 283 or 284 or 384 or 423 or 573 or 608 => 339,
        342 or 343 or 344 or 385 or 425 or 574 or 609 => 340,
        345 or 346 or 347 or 386 or 424 or 575 or 610 => 341,
        649 or 650 or 651 or 652 or 653 or 654 or 655 => 641,
        980 or 981 or 982 or 983 or 984 or 985 or 999 => 979,
        _ => territoryId,
    };

    public static uint? LandSetOf(uint district) => district switch
    {
        339 => 0,
        340 => 1,
        341 => 2,
        641 => 3,
        979 => 4,
        _ => null,
    };
}
