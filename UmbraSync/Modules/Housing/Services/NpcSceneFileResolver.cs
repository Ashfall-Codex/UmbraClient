using Microsoft.Extensions.Logging;
using System.Diagnostics;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Enum;
using UmbraSync.FileCache;
using UmbraSync.PlayerData.Factories;
using UmbraSync.WebAPI.Files;
using UmbraSync.WebAPI.Files.Models;

namespace UmbraSync.Modules.Housing.Services;

public sealed class NpcModsTooLargeException(long totalBytes)
    : Exception($"Mods de PNJ trop volumineux : {totalBytes} octets à télécharger")
{
    public long TotalBytes { get; } = totalBytes;
}

public sealed class NpcSceneFileResolver(ILogger<NpcSceneFileResolver> logger, FileCacheManager fileCacheManager,
    FileDownloadManagerFactory fileDownloadManagerFactory) : IDisposable
{
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    private readonly Lock _lock = new();
    private readonly List<FileDownloadManager> _downloadManagers = [];
    private readonly Stack<FileDownloadManager> _idleManagers = new();
    private bool _disposed;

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

    public Task<Dictionary<string, string>> ResolveOrDownloadAsync(string downloadId, IEnumerable<HousingNpcEntry> entries,
        HousingLoadTracker.Operation load, CancellationToken token)
        => ResolveOrDownloadAsync(downloadId, entries, load, maxDownloadBytes: null, token);

    public async Task<Dictionary<string, string>> ResolveOrDownloadAsync(string downloadId, IEnumerable<HousingNpcEntry> entries,
        HousingLoadTracker.Operation load, long? maxDownloadBytes, CancellationToken token)
    {
        var wanted = CollectFiles(entries);
        var files = await ResolveAsync(wanted.Keys, load, token).ConfigureAwait(false);
        var missing = wanted.Where(f => !files.ContainsKey(f.Key))
            .Select(f => new FileReplacementData { Hash = f.Key, GamePaths = f.Value.GamePaths })
            .ToList();
        if (missing.Count == 0) return files;

        await DownloadAsync(downloadId, missing, load, maxDownloadBytes, token).ConfigureAwait(false);
        var downloaded = await ResolveAsync(missing.Select(f => f.Hash).ToList(), load, token).ConfigureAwait(false);
        foreach (var (hash, path) in downloaded) files[hash] = path;
        return files;
    }

    public async Task<IReadOnlyDictionary<string, long>?> MeasureMissingAsync(string downloadId, IReadOnlyCollection<FileReplacementData> wanted, CancellationToken token)
    {
        var missing = await Task.Run(() => wanted.Where(f => fileCacheManager.GetFileCacheByHash(f.Hash) == null)
            .Select(f => new FileReplacementData { Hash = f.Hash, GamePaths = f.GamePaths }).ToList(), token).ConfigureAwait(false);
        if (missing.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);

        var manager = RentDownloadManager();
        if (manager == null) return null;
        try
        {
            var transfers = await manager.InitiateDownloadList(downloadId, missing, token).ConfigureAwait(false);
            return transfers.DistinctBy(t => t.Hash, StringComparer.Ordinal).ToDictionary(t => t.Hash, t => t.Total, StringComparer.Ordinal);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Taille à télécharger inconnue pour {DownloadId}", downloadId);
            return null;
        }
        finally
        {
            ReturnDownloadManager(manager);
        }
    }

    private async Task DownloadAsync(string downloadId, List<FileReplacementData> missing,
        HousingLoadTracker.Operation load, long? maxDownloadBytes, CancellationToken token)
    {
        var manager = RentDownloadManager();
        if (manager == null) return;

        try
        {
            logger.LogInformation("Scène PNJ {DownloadId} : téléchargement de {Count} fichier(s) de mod", downloadId, missing.Count);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(DownloadTimeout);
            var progress = new FileDownloadStatus { TotalFiles = missing.Count };
            load.EnterDownload(progress);
            var transfers = await manager.InitiateDownloadList(downloadId, missing, cts.Token).ConfigureAwait(false);
            long totalBytes = transfers.Sum(t => t.Total);
            if (totalBytes > maxDownloadBytes) throw new NpcModsTooLargeException(totalBytes);
            await manager.DownloadFiles(downloadId, missing, cts.Token, progress).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not NpcModsTooLargeException && !token.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Téléchargement des mods de la scène PNJ {DownloadId} échoué", downloadId);
        }
        finally
        {
            ReturnDownloadManager(manager);
        }
        token.ThrowIfCancellationRequested();
    }

    private FileDownloadManager? RentDownloadManager()
    {
        lock (_lock)
        {
            if (_disposed) return null;
            if (_idleManagers.TryPop(out var idle)) return idle;
            var created = fileDownloadManagerFactory.Create();
            _downloadManagers.Add(created);
            return created;
        }
    }

    private void ReturnDownloadManager(FileDownloadManager manager)
    {
        lock (_lock)
        {
            if (_disposed) return;
            manager.ClearDownload();
            _idleManagers.Push(manager);
        }
    }

    public void Dispose()
    {
        List<FileDownloadManager> managers;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            managers = [.. _downloadManagers];
            _downloadManagers.Clear();
            _idleManagers.Clear();
        }

        foreach (var manager in managers)
        {
            try
            {
                manager.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Libération d'un gestionnaire de téléchargement de scène PNJ échouée");
            }
        }
    }
}
