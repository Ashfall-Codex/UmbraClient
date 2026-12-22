using Microsoft.Extensions.Logging;

namespace UmbraSync.Services;

public static class LegacyCacheMigration
{
    private const string ProfilePrefix = "profile_cache_";
    private const string LastSeenPrefix = "profile_cache_lastseen_";
    private const string ImagesPrefix = "profile_cache_images_";
    private const string IndexExtension = ".json";

    public static void Run(string configDirectory, CacheFolders folders, ILogger logger)
    {
        int moved = 0;
        foreach (var (source, target) in FindDirectories(configDirectory, folders, logger))
            moved += Try(() => MoveDirectory(source, target), logger);

        foreach (var file in List(() => Directory.GetFiles(configDirectory, $"{ProfilePrefix}*"), logger))
            moved += Try(() => MoveIndex(file, folders), logger);

        if (moved > 0) logger.LogInformation("Caches regroupés dans le dossier cache : {Count} élément(s) déplacé(s)", moved);
    }

    public static bool HasPendingIndex(string configDirectory, string uid)
        => File.Exists(Path.Combine(configDirectory, $"{ProfilePrefix}{uid}{IndexExtension}"))
            || File.Exists(Path.Combine(configDirectory, $"{LastSeenPrefix}{uid}{IndexExtension}"));

    private static IEnumerable<(string Source, string Target)> FindDirectories(string configDirectory, CacheFolders folders, ILogger logger)
    {
        yield return (Path.Combine(configDirectory, "syncshell_profiles"), folders.Syncshells);
        yield return (Path.Combine(configDirectory, "decor-previews"), folders.Previews);
        yield return (Path.Combine(configDirectory, "housing-content"), folders.Housing);

        foreach (var directory in List(() => Directory.GetDirectories(configDirectory, $"{ImagesPrefix}*"), logger))
        {
            var uid = Path.GetFileName(directory)[ImagesPrefix.Length..];
            if (uid.Length > 0) yield return (directory, folders.ProfileImagesOf(uid));
        }
    }

    private static bool MoveIndex(string file, CacheFolders folders)
    {
        var name = Path.GetFileName(file);
        if (!name.EndsWith(IndexExtension, StringComparison.OrdinalIgnoreCase))
        {
            if (name.EndsWith($"{IndexExtension}.tmp", StringComparison.OrdinalIgnoreCase)) File.Delete(file);
            return false;
        }

        bool lastSeen = name.StartsWith(LastSeenPrefix, StringComparison.OrdinalIgnoreCase);
        var uid = name[(lastSeen ? LastSeenPrefix : ProfilePrefix).Length..^IndexExtension.Length];
        if (uid.Length == 0) return false;

        MoveFile(file, lastSeen ? folders.LastSeenIndexOf(uid) : folders.ProfileIndexOf(uid));
        return true;
    }

    private static bool MoveDirectory(string source, string target)
    {
        if (!Directory.Exists(source)) return false;

        if (!Directory.Exists(target))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(source, target);
            return true;
        }

        foreach (var file in Directory.GetFiles(source)) MoveFile(file, Path.Combine(target, Path.GetFileName(file)));
        Directory.Delete(source);
        return true;
    }

    private static void MoveFile(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(source)) File.Delete(source);
        else File.Move(source, target, overwrite: true);
    }

    private static string[] List(Func<string[]> list, ILogger logger)
    {
        try
        {
            return list();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Anciens caches illisibles");
            return [];
        }
    }

    private static int Try(Func<bool> move, ILogger logger)
    {
        try
        {
            return move() ? 1 : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Un ancien cache n'a pas pu être déplacé, nouvel essai au prochain démarrage");
            return 0;
        }
    }
}
