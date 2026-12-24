namespace UmbraSync.Modules.Housing.Services;

public sealed record ArrivalReach(float Enter, float Leave, float Together, float SameSpot)
{
    public static readonly ArrivalReach Area = new(150f, 200f, 150f, 150f);
    public static readonly ArrivalReach Residential = new(10f, 15f, 40f, 15f);
}
