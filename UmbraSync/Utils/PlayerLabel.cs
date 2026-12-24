namespace UmbraSync.Utils;

public static class PlayerLabel
{
    public static string Of(string? name, string uid)
        => string.IsNullOrWhiteSpace(name) || string.Equals(name, uid, StringComparison.OrdinalIgnoreCase) ? uid : $"{name} ({uid})";
}
