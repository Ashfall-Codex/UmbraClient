using System.Globalization;
using System.Text.Json;

namespace UmbraSync.Services.CharaData;

public static class UfcHeels
{
    public const float MaxOffset = 2f;
    private const float Epsilon = 0.00001f;

    public static float? ReadOffset(string? heelsData)
    {
        if (string.IsNullOrWhiteSpace(heelsData)) return null;
        try
        {
            using var document = JsonDocument.Parse(heelsData);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("DefaultOffset", out var value)
                || value.ValueKind != JsonValueKind.Number
                || !value.TryGetSingle(out float offset))
            {
                return null;
            }

            return float.IsFinite(offset) && MathF.Abs(offset) is > Epsilon and <= MaxOffset ? offset : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string KeepOffsetOnly(string? heelsData)
        => ReadOffset(heelsData) is { } offset
            ? string.Create(CultureInfo.InvariantCulture, $"{{\"DefaultOffset\":{offset},\"Version\":2}}")
            : string.Empty;
}
