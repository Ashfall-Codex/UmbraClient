namespace UmbraSync.Modules.Housing.Services;

public sealed record HousingRedrawTarget(bool Outdoor, IReadOnlySet<ushort> ModelKeys, bool HasUnmappedPaths)
{
    private const string OutdoorFurnitureRoot = "bgcommon/hou/outdoor/general/";
    private const string ZoneDecorRoot = "bg/";

    public static HousingRedrawTarget Empty { get; } = new(false, new HashSet<ushort>(), false);

    public static HousingRedrawTarget Build(IEnumerable<string> gamePaths, bool outdoor)
    {
        string furnitureRoot = outdoor ? OutdoorFurnitureRoot : HousingSharePathPolicy.IndoorRoot;
        var modelKeys = new HashSet<ushort>();
        bool unmapped = false;

        foreach (string path in gamePaths)
        {
            if (path.StartsWith(ZoneDecorRoot, StringComparison.OrdinalIgnoreCase)
                || (outdoor ? HousingSharePathPolicy.IsIndoorPath(path) : path.StartsWith(HousingSharePathPolicy.OutdoorRoot, StringComparison.OrdinalIgnoreCase)))
                continue;

            string? key = path.StartsWith(furnitureRoot, StringComparison.OrdinalIgnoreCase) ? HousingSharePathPolicy.ExtractFurnitureKey(path) : null;
            if (key != null && ushort.TryParse(key.AsSpan(key.LastIndexOf('/') + 1), out ushort modelKey)) modelKeys.Add(modelKey);
            else unmapped = true;
        }

        return new HousingRedrawTarget(outdoor, modelKeys, unmapped);
    }

    public HousingRedrawTarget Without(HousingRedrawTarget other)
        => other.Outdoor != Outdoor ? this : this with { ModelKeys = ModelKeys.Except(other.ModelKeys).ToHashSet() };
}
