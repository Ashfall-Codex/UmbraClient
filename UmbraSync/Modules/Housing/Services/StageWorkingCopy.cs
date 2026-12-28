using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using UmbraSync.MareConfiguration.Models;

namespace UmbraSync.Modules.Housing.Services;

public enum StageCopyProblem
{
    None,
    NewerFormat,
    Unsafe,
    Moved,
    Incomplete,
    TooLarge,
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct StageBaseRevision(int? Value, bool IsConflict);

public static class StageWorkingCopy
{
    public const string FolderName = "UmbraSync";
    public const int KeptBackups = 3;
    private const string DefaultName = "Decor";
    private const string Extension = ".json";
    private const int MaxNameLength = 48;
    private const float Tolerance = 0.0001f;

    public static string FileNameFor(string stageName, Guid shareId)
    {
        var name = new StringBuilder();
        foreach (char c in stageName ?? string.Empty)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') name.Append(c);
            else if (name.Length > 0 && name[^1] != ' ') name.Append(' ');
            if (name.Length >= MaxNameLength) break;
        }
        string cleaned = name.ToString().Trim();
        return $"{(cleaned.Length == 0 ? DefaultName : cleaned)}-{shareId.ToString("N")[..8]}{Extension}";
    }

    public static string? NewPath(string folder, string fileName, Func<string, bool> exists)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string path = Path.Combine(folder, fileName);
        int copy = 2;
        while (exists(path)) path = Path.Combine(folder, $"{stem} ({copy++}){Extension}");
        return IsInside(folder, path) ? path : null;
    }

    public static bool IsInside(string folder, string path)
        => Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static bool IsSamePath(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
            && string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    public static string? LibraryOf(IEnumerable<string> stageFiles)
    {
        string? library = null;
        foreach (string file in stageFiles)
        {
            string full = Path.GetFullPath(file);
            library ??= Path.GetDirectoryName(full);
            while (library != null && !IsInside(library, full)) library = Path.GetDirectoryName(library);
            if (library == null) return null;
        }
        if (library == null) return null;
        if (string.Equals(Path.GetFileName(library), FolderName, StringComparison.OrdinalIgnoreCase)) library = Path.GetDirectoryName(library);
        return library == null || Path.GetDirectoryName(library) == null ? null : library;
    }

    public static string NpcHashOf(byte[]? block) => block is { Length: > 0 } ? Convert.ToHexString(SHA256.HashData(block)) : string.Empty;

    public static bool HasSameNpcs(StageShareLink? link, byte[]? block) => string.Equals(link?.NpcHash, NpcHashOf(block), StringComparison.Ordinal);

    public static string HashOf(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static bool IsNeutral(StageSharePlaintextV1 content)
        => content.Translation is { Length: 3 } t && content.Rotation is { Length: 4 } r
            && IsNeutral(new Vector3(t[0], t[1], t[2]), new Quaternion(r[0], r[1], r[2], r[3]), content.UniformScale);

    public static bool IsNeutral(Vector3 translation, Quaternion rotation, float scale)
        => MathF.Abs(translation.X) <= Tolerance && MathF.Abs(translation.Y) <= Tolerance && MathF.Abs(translation.Z) <= Tolerance
            && MathF.Abs(rotation.X) <= Tolerance && MathF.Abs(rotation.Y) <= Tolerance && MathF.Abs(rotation.Z) <= Tolerance
            && MathF.Abs(MathF.Abs(rotation.W) - 1f) <= Tolerance
            && (scale == 0f || MathF.Abs(scale - 1f) <= Tolerance);

    public static StageCopyProblem Check(StageSharePlaintextV1 content, JsonNode root, IReadOnlyCollection<StageShareModRef> readable, int supportedVersion, long maxModBytes,
        Func<string, bool> isUnrootedPath, Func<string, bool> isFileHash)
    {
        if (content.StageFormatVersion > supportedVersion || StageDefinitionRewriter.ReadFormatVersion(root) > supportedVersion) return StageCopyProblem.NewerFormat;
        if (!StageDefinitionRewriter.IsReceivedDefinitionSafe(root, isUnrootedPath, isFileHash)) return StageCopyProblem.Unsafe;
        if (!IsNeutral(content)) return StageCopyProblem.Moved;
        if (readable.Count != (content.ModFiles?.Count ?? 0)) return StageCopyProblem.Incomplete;
        return readable.Sum(f => f.Size) > maxModBytes ? StageCopyProblem.TooLarge : StageCopyProblem.None;
    }

    public static StageBaseRevision BaseFor(StageShareLink? link, string path, int? online, bool canAdoptOnline, bool overwrite)
    {
        if (online is not { } current) return new StageBaseRevision(null, false);
        if (overwrite) return new StageBaseRevision(current, false);
        if (link?.BaseRevision is { } known && IsSamePath(link.Path, path)) return new StageBaseRevision(known, known != current);
        return new StageBaseRevision(current, !canAdoptOnline);
    }

    public static StageShareLink? Find(IEnumerable<StageShareLink> links, Guid shareId, string scope)
        => links.FirstOrDefault(l => l.ShareId == shareId && string.Equals(l.Scope, scope, StringComparison.Ordinal));

    public static List<StageShareLink> With(IEnumerable<StageShareLink> links, StageShareLink link) => [.. Without(links, link.ShareId, link.Scope), link];

    public static List<StageShareLink> Without(IEnumerable<StageShareLink> links, Guid shareId, string scope)
        => [.. links.Where(l => l.ShareId != shareId || !string.Equals(l.Scope, scope, StringComparison.Ordinal))];

    public static List<StageShareLink> Revoked(IEnumerable<StageShareLink> links, IReadOnlySet<Guid> granted, string scope)
        => [.. links.Where(l => l.IsDelegated && string.Equals(l.Scope, scope, StringComparison.Ordinal) && !granted.Contains(l.ShareId))];
}
