namespace UmbraSync.Modules.Housing.Services;

public static class HousingScanPolicy
{
    public const string GeneratedModPrefix = "UmbraHousing_";

    public static bool IsGenerated(string modDirName) => modDirName.StartsWith(GeneratedModPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool CanComplete(string generatedMod, IReadOnlySet<Guid> ownShares, IReadOnlyDictionary<string, List<string>> disabledMods,
        IReadOnlySet<string> enabledMods, bool hasSource)
    {
        if (!IsGenerated(generatedMod)
            || !Guid.TryParseExact(generatedMod[GeneratedModPrefix.Length..], "N", out var shareId)
            || !ownShares.Contains(shareId))
            return false;

        return !hasSource
            || (disabledMods.TryGetValue(shareId.ToString("N"), out var mods) && mods.Exists(mod => !enabledMods.Contains(mod)));
    }

    public static Dictionary<string, string> MissingFrom(IReadOnlyDictionary<string, string> scanned, IReadOnlyDictionary<string, string> online, bool outdoor)
    {
        var furniture = scanned.Keys.Select(HousingSharePathPolicy.ExtractFurnitureKey).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths = scanned.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return online.Where(f => (outdoor || !f.Key.StartsWith(HousingSharePathPolicy.OutdoorRoot, StringComparison.OrdinalIgnoreCase)) && !paths.Contains(f.Key)
                && (HousingSharePathPolicy.ExtractFurnitureKey(f.Key) is not { } key || !furniture.Contains(key)))
            .ToDictionary(StringComparer.Ordinal);
    }

    public static int CountFurniture(IEnumerable<string> gamePaths)
        => gamePaths.Select(p => HousingSharePathPolicy.ExtractFurnitureKey(p) ?? p[..Math.Max(p.LastIndexOf('/'), 0)]).Distinct(StringComparer.OrdinalIgnoreCase).Count();
}
