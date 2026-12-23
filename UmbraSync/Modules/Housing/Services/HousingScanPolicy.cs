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
}
