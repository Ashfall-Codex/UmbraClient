using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.CharaData;

namespace UmbraSync.Utils;

public static class GamePathPolicy
{
    public const int MaxGamePathLength = 260;
    private const int MaxExtensionLength = 8;
    private const string FallbackExtension = "dat";
    private const string ForbiddenChars = "\\:*?\"<>|";
    private static readonly string[] ModFileExtensions =
        [".mdl", ".tex", ".mtrl", ".tmb", ".pap", ".avfx", ".atex", ".sklb", ".eid", ".phyb", ".pbd", ".scd", ".skp", ".shpk", ".kdb"];

    public static bool IsUnrootedPath([NotNullWhen(true)] string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxGamePathLength || path[0] == ' ' || path[0] == '/')
            return false;

        foreach (char c in path)
        {
            if (c < 0x20 || c > 0x7E || ForbiddenChars.Contains(c))
                return false;
        }
        return true;
    }

    public static bool IsSafeGamePath([NotNullWhen(true)] string? path)
    {
        if (!IsUnrootedPath(path))
            return false;

        int segments = 0;
        int start = 0;
        while (start <= path.Length)
        {
            int end = path.IndexOf('/', start);
            if (end < 0)
                end = path.Length;

            ReadOnlySpan<char> segment = path.AsSpan(start, end - start);
            if (segment.IsEmpty || segment.IndexOfAnyExcept('.', ' ') < 0)
                return false;

            segments++;
            start = end + 1;
        }

        return segments >= 2 && IsSafeExtension(ExtensionOf(path));
    }

    public static bool IsSafeFileGamePath([NotNullWhen(true)] string? path)
    {
        if (!IsSafeGamePath(path))
            return false;

        foreach (string extension in ModFileExtensions)
        {
            if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsFileHash([NotNullWhen(true)] string? hash)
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

    public static string SafeCacheExtension(string? extension)
        => IsSafeExtension(extension.AsSpan()) ? extension! : FallbackExtension;

    public static string[] SafeGamePaths(IEnumerable<string?>? gamePaths)
        => Keep(gamePaths, IsSafeGamePath);

    public static string[] SafeFileGamePaths(IEnumerable<string?>? gamePaths)
        => Keep(gamePaths, IsSafeFileGamePath);

    public static List<GamePathEntry> SafeFiles(IEnumerable<GamePathEntry?>? entries, ILogger? logger = null)
        => Filter(entries, entry => IsFileHash(entry.HashOrFileSwap) && IsSafeFileGamePath(entry.GamePath), logger, "fichier");

    public static List<GamePathEntry> SafeSwaps(IEnumerable<GamePathEntry?>? entries, ILogger? logger = null)
        => Filter(entries, entry => IsSafeGamePath(entry.HashOrFileSwap) && IsSafeFileGamePath(entry.GamePath), logger, "file swap");

    public static int Sanitize(CharacterData? data)
    {
        if (data == null)
            return 0;

        int rejected = 0;
        data.FileReplacements ??= new();
        foreach (var kind in data.FileReplacements.Keys.ToList())
        {
            List<FileReplacementData> kept = [];
            foreach (FileReplacementData? replacement in data.FileReplacements[kind] ?? [])
            {
                if (replacement == null)
                {
                    rejected++;
                    continue;
                }

                string[] declared = replacement.GamePaths ?? [];
                string[] safe = SafeFileGamePaths(declared);
                bool safeTarget = string.IsNullOrEmpty(replacement.FileSwapPath)
                    ? IsFileHash(replacement.Hash)
                    : IsSafeGamePath(replacement.FileSwapPath);
                if (!safeTarget || safe.Length == 0)
                {
                    rejected += Math.Max(1, declared.Length);
                    continue;
                }

                rejected += declared.Length - safe.Length;
                if (safe.Length != declared.Length)
                    replacement.GamePaths = safe;
                kept.Add(replacement);
            }

            data.FileReplacements[kind] = kept;
        }

        return rejected;
    }

    private static string[] Keep(IEnumerable<string?>? gamePaths, Func<string?, bool> isSafe)
    {
        List<string> kept = [];
        foreach (string? gamePath in gamePaths ?? [])
        {
            if (gamePath != null && isSafe(gamePath))
                kept.Add(gamePath);
        }
        return [.. kept];
    }

    private static List<GamePathEntry> Filter(IEnumerable<GamePathEntry?>? entries, Func<GamePathEntry, bool> isSafe, ILogger? logger, string kind)
    {
        List<GamePathEntry> kept = [];
        int rejected = 0;
        foreach (GamePathEntry? entry in entries ?? [])
        {
            if (entry != null && isSafe(entry))
                kept.Add(entry);
            else
                rejected++;
        }

        if (rejected > 0)
            logger?.LogWarning("{Count} entrée(s) de type {Kind} ignorée(s) : chemin ou hash non conforme", rejected, kind);
        return kept;
    }

    private static ReadOnlySpan<char> ExtensionOf(string path)
    {
        ReadOnlySpan<char> fileName = path.AsSpan(path.LastIndexOf('/') + 1);
        int dot = fileName.LastIndexOf('.');
        return dot <= 0 ? ReadOnlySpan<char>.Empty : fileName[(dot + 1)..];
    }

    private static bool IsSafeExtension(ReadOnlySpan<char> extension)
    {
        if (extension.IsEmpty || extension.Length > MaxExtensionLength)
            return false;

        foreach (char c in extension)
        {
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        }
        return true;
    }
}
