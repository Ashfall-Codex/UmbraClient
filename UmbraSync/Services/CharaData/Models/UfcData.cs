using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace UmbraSync.Services.CharaData.Models;

public enum UfcQuality
{
    Original = 0,
    Standard = 1,
    Light = 2,
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct UfcProgress(int Done, int Total);

public sealed record UfcBlock
{
    public const string FormatName = "UFC";
    public const int CurrentVersion = 1;

    public string Format { get; set; } = FormatName;
    public int Version { get; set; } = CurrentVersion;
    public string Generator { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string Quality { get; set; } = nameof(UfcQuality.Original);
    public string? HeelsData { get; set; } = string.Empty;
    public string? HonorificData { get; set; } = string.Empty;
    public string? MoodlesData { get; set; } = string.Empty;
    public Dictionary<string, UfcFileInfo?>? Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsValid => string.Equals(Format, FormatName, StringComparison.Ordinal) && Version >= 1;

    [JsonIgnore]
    public UfcQuality? KnownQuality => Enum.TryParse<UfcQuality>(Quality, out var quality) && Enum.IsDefined(quality) ? quality : null;

    public string? GetExpectedBlake3(string hash)
        => IsValid && Files != null && Files.TryGetValue(hash, out var file) && !string.IsNullOrEmpty(file?.Blake3) ? file.Blake3 : null;
}

public sealed record UfcFileInfo
{
    public string Blake3 { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }
}
