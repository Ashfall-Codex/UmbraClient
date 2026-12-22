using Microsoft.Extensions.Logging;
using System.Diagnostics;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Enum;
using UmbraSync.FileCache;

namespace UmbraSync.Modules.Housing.Services;

public sealed class NpcSceneFileResolver(ILogger<NpcSceneFileResolver> logger, FileCacheManager fileCacheManager)
{
    public static Dictionary<string, FileReplacementData> CollectFiles(IEnumerable<HousingNpcEntry> entries)
    {
        var files = new Dictionary<string, FileReplacementData>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.LiveData == null || !entry.LiveData.FileReplacements.TryGetValue(ObjectKind.Player, out var replacements)) continue;
            foreach (var replacement in replacements)
            {
                if (!string.IsNullOrEmpty(replacement.FileSwapPath) || string.IsNullOrEmpty(replacement.Hash)) continue;
                files.TryAdd(replacement.Hash, replacement);
            }
        }
        return files;
    }

    public Task<Dictionary<string, string>> ResolveAsync(IReadOnlyCollection<string> hashes,
        HousingLoadTracker.Operation load, CancellationToken token)
    {
        load.Enter(HousingLoadPhase.CheckingFiles, hashes.Count);
        return Task.Run(() =>
        {
            var elapsed = Stopwatch.StartNew();
            var resolved = new Dictionary<string, string>(hashes.Count, StringComparer.Ordinal);
            foreach (string hash in hashes)
            {
                token.ThrowIfCancellationRequested();
                var file = fileCacheManager.GetFileCacheByHash(hash);
                if (file != null)
                {
                    fileCacheManager.MarkUsed(file);
                    resolved[hash] = file.ResolvedFilepath;
                }
                load.Step();
            }

            logger.LogInformation("Scène PNJ : {Found} fichier(s) présent(s) sur {Total}, vérifiés en {Elapsed} ms",
                resolved.Count, hashes.Count, elapsed.ElapsedMilliseconds);
            return resolved;
        }, token);
    }
}
