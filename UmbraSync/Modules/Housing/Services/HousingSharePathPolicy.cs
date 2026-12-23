namespace UmbraSync.Modules.Housing.Services;

public static class HousingSharePathPolicy
{
    private const int MaxGamePathLength = 260;
    private const string HousingCommonPrefix = "bgcommon/hou/";
    public const string IndoorRoot = "bgcommon/hou/indoor/";
    public const string OutdoorRoot = "bgcommon/hou/outdoor/";
    private const string HousingZonePrefix = "bg/ffxiv/";
    private const string HousingZoneSegment = "/hou/";
    private const string InteriorZoneSegment = "/ind/";
    private const string HousingPartsPrefix = "bgcommon/hou/dyna/";
    private static readonly string[] InteriorPrefixes =
    [
        IndoorRoot,
        "bgcommon/hou/craft/",
        "bgcommon/hou/dyna/mat/",
        "bgcommon/hou/dyna/lmp/",
        "bgcommon/hou/common/envroom/",
        "bgcommon/hou/common/factory/",
        "bgcommon/hou/common/lightshaft/",
        "bgcommon/hou/common/mantion/",
    ];
    private static readonly string[] SharedPartSegments = ["/dor/", "/wid/"];
    private static readonly string[] AllowedExtensions = [".mdl", ".tex", ".mtrl", ".sgb", ".lgb"];
    private static readonly char[] ForbiddenChars = ['\\', ':', '*', '?', '"', '<', '>', '|'];
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static bool IsSafeGamePath(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || gamePath.Length > MaxGamePathLength)
            return false;

        foreach (char c in gamePath)
        {
            if (c < 0x20 || c > 0x7E || Array.IndexOf(ForbiddenChars, c) >= 0)
                return false;
        }

        foreach (string segment in gamePath.Split('/'))
        {
            if (segment.Length == 0)
                return false;
            if (segment[0] == '.' || segment[0] == ' ')
                return false;
            if (segment[^1] == '.' || segment[^1] == ' ')
                return false;
            if (IsReservedDeviceName(segment))
                return false;
        }

        return IsHousingPath(gamePath) && HasAllowedExtension(gamePath);
    }

    private static bool IsReservedDeviceName(string segment)
    {
        int dot = segment.IndexOf('.');
        string stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ');
        return ReservedDeviceNames.Contains(stem);
    }

    public static bool IsHousingPath(string gamePath)
    {
        if (gamePath.StartsWith(HousingCommonPrefix, StringComparison.OrdinalIgnoreCase))
            return true;

        return gamePath.StartsWith(HousingZonePrefix, StringComparison.OrdinalIgnoreCase)
            && gamePath.Contains(HousingZoneSegment, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsIndoorPath(string gamePath)
        => Array.Exists(InteriorPrefixes, p => gamePath.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            || (gamePath.StartsWith(HousingZonePrefix, StringComparison.OrdinalIgnoreCase)
                && gamePath.Contains(InteriorZoneSegment, StringComparison.OrdinalIgnoreCase));

    public static bool ServesIndoors(string gamePath)
        => IsIndoorPath(gamePath)
            || (gamePath.StartsWith(HousingPartsPrefix, StringComparison.OrdinalIgnoreCase)
                && Array.Exists(SharedPartSegments, s => gamePath.Contains(s, StringComparison.OrdinalIgnoreCase)));

    public static bool BelongsTo(string gamePath, bool outdoor) => !outdoor || !IsIndoorPath(gamePath);

    public static string? ExtractFurnitureKey(string gamePath)
    {
        string[] segments = gamePath.Split('/');
        int index = Array.FindIndex(segments, s => s.Length is >= 3 and <= 5 && int.TryParse(s, System.Globalization.NumberStyles.None, null, out _));
        return index < 0 ? null : string.Join('/', segments[..(index + 1)]);
    }

    public static bool HasAllowedExtension(string gamePath)
    {
        foreach (string ext in AllowedExtensions)
        {
            if (gamePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsValidFileHash(string? hash)
    {
        if (hash == null || (hash.Length != 40 && hash.Length != 64))
            return false;

        foreach (char c in hash)
        {
            if (!char.IsAsciiHexDigit(c))
                return false;
        }
        return true;
    }

    public static bool TryResolveInside(string? rootDirectory, string? gamePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrEmpty(rootDirectory) || !IsSafeGamePath(gamePath))
            return false;

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
            string candidate = Path.GetFullPath(Path.Combine(root, gamePath!.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
