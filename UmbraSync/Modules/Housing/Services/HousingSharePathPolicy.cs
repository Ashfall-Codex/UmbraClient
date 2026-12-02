namespace UmbraSync.Modules.Housing.Services;

public static class HousingSharePathPolicy
{
    private const int MaxGamePathLength = 260;
    private const string HousingCommonPrefix = "bgcommon/hou/";
    private const string HousingZonePrefix = "bg/ffxiv/";
    private const string HousingZoneSegment = "/hou/";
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
