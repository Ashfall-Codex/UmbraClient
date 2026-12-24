using UmbraSync.Services.CharaData.Models;

namespace UmbraSync.Services.CharaData;

public static class UfcFileName
{
    private const string McdfExtension = ".mcdf";
    private const string UfcMarker = ".ufc";

    public static string For(string name, UfcQuality quality)
        => quality == UfcQuality.Original ? name + McdfExtension : name + UfcMarker + McdfExtension;

    public static string DisplayName(string fileName)
    {
        var name = TrimEnd(fileName, McdfExtension);
        var withoutMarker = TrimEnd(name, UfcMarker);
        return withoutMarker.Length == 0 ? name : withoutMarker;
    }

    private static string TrimEnd(string value, string suffix)
        => value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? value[..^suffix.Length] : value;
}
