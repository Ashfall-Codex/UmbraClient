using System.Buffers.Text;
using System.Text.Json;

namespace UmbraSync.WebAPI.SignalR;

public static class JwtLifetime
{
    private static readonly TimeSpan MaxRenewalMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinRenewalAge = TimeSpan.FromMinutes(1);

    public static TimeSpan? RenewAfter(string? token)
    {
        if (Read(token) is not { } lifetime || lifetime <= TimeSpan.Zero) return null;

        TimeSpan half = lifetime / 2;
        TimeSpan renewAfter = lifetime - (half < MaxRenewalMargin ? half : MaxRenewalMargin);
        return renewAfter < MinRenewalAge ? MinRenewalAge : renewAfter;
    }

    public static TimeSpan? Read(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;

        string[] parts = token.Split('.');
        if (parts.Length != 3) return null;

        try
        {
            byte[] payload = Base64Url.DecodeFromChars(parts[1]);
            using JsonDocument document = JsonDocument.Parse(new ReadOnlyMemory<byte>(payload));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            long? expires = ReadSeconds(root, "exp");
            long? issued = ReadSeconds(root, "iat") ?? ReadSeconds(root, "nbf");
            if (expires is null || issued is null) return null;

            return TimeSpan.FromSeconds((double)(expires.Value - issued.Value));
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static long? ReadSeconds(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number) return null;
        if (value.TryGetInt64(out long seconds)) return seconds;
        return value.TryGetDouble(out double fractional) ? (long)fractional : null;
    }
}
