using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using UmbraSync.API.Data;
using UmbraSync.Core.Abstractions;
using UmbraSync.FileCache;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Utils;

namespace UmbraSync.PlayerData.Handlers;

public sealed class PairAssetResolver
{
    private readonly ILogger _logger;
    private readonly UserData _userData;
    private readonly IFileCacheLookup _fileCache;
    private readonly CompressedAlternateManager _compressedAlternateManager;
    private readonly IForbiddenTransferRegistry _forbiddenTransfers;
    private readonly ITextureCompressionSettings _compressionSettings;

    public PairAssetResolver(ILogger logger, UserData userData, IFileCacheLookup fileCache,
        CompressedAlternateManager compressedAlternateManager, IForbiddenTransferRegistry forbiddenTransfers,
        ITextureCompressionSettings compressionSettings)
    {
        _logger = logger;
        _userData = userData;
        _fileCache = fileCache;
        _compressedAlternateManager = compressedAlternateManager;
        _forbiddenTransfers = forbiddenTransfers;
        _compressionSettings = compressionSettings;
    }
    
    public sealed record Resolution(
        List<FileReplacementData> MissingFiles,
        HashSet<string> LocallyPresentFiles,
        Dictionary<(string GamePath, string? Hash), string> ModdedPaths);
    public TextureCompressionMode ComputeCompressedAlternateUsage()
    {
        foreach (var uid in _compressionSettings.UidsToOverride)
        {
            if (string.Equals(uid, _userData.UID, StringComparison.Ordinal)
                || string.Equals(uid, _userData.Alias, StringComparison.Ordinal))
            {
                return TextureCompressionMode.AlwaysSourceQuality;
            }
        }

        return _compressionSettings.Mode;
    }

    private const int MaxResolveAttempts = 3;
    
    public Resolution Resolve(Guid applicationBase, CharacterData charaData, TextureCompressionMode compressedUsage, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return ResolveOnce(applicationBase, charaData, compressedUsage, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxResolveAttempts)
            {
                _logger.LogWarning(ex, "[BASE-{appBase}] Replacement calculation failed (attempt {attempt}/{max}), retrying",
                    applicationBase, attempt, MaxResolveAttempts);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[BASE-{appBase}] Something went wrong during calculation replacements", applicationBase);
                throw new InvalidOperationException("Replacement calculation failed after " + MaxResolveAttempts + " attempts", ex);
            }
        }
    }

    private Resolution ResolveOnce(Guid applicationBase, CharacterData charaData, TextureCompressionMode compressedUsage, CancellationToken token)
    {
        Stopwatch st = Stopwatch.StartNew();
        ConcurrentBag<FileReplacementData> missingFiles = [];
        Dictionary<(string GamePath, string? Hash), string> moddedDictionary;
        HashSet<string> locallyPresentFiles;
        ConcurrentDictionary<(string GamePath, string? Hash), string> outputDict = new();
        var locallyPresentFileSet = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        bool hasMigrationChanges = false;

        try
        {

            var replacementList = charaData.FileReplacements
                .SelectMany(k => k.Value.Where(v => string.IsNullOrEmpty(v.FileSwapPath)))
                .Where(v => !string.IsNullOrWhiteSpace(v.Hash))
                .ToList();

            var blankHashes = charaData.FileReplacements
                .SelectMany(k => k.Value)
                .Count(v => string.IsNullOrEmpty(v.FileSwapPath) && string.IsNullOrWhiteSpace(v.Hash));
            if (blankHashes > 0)
            {
                _logger.LogWarning("[BASE-{appBase}] {count} remplacement(s) ignoré(s) : ni chemin de swap ni hash",
                    applicationBase, blankHashes);
            }

            Parallel.ForEach(replacementList, new ParallelOptions()
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = 4
            },
            (item) =>
            {
                token.ThrowIfCancellationRequested();

                var replacementItem = item;
                var fileCache = _fileCache.GetByHash(item.Hash, preferSubst: true);
                // "confirmed" = on connaît le statut d'alternate de ce hash (existe ou n'existera jamais).
                bool confirmed = _compressedAlternateManager.TryGetCachedCompressedAlternate(item.Hash, out var altHash);
                if (!confirmed && !CanHaveCompressedAlternate(item.GamePaths)) confirmed = true;

                if (compressedUsage == TextureCompressionMode.AlwaysSourceQuality)
                {
                    // Rien : on garde la source.
                }
                else if (compressedUsage == TextureCompressionMode.CompressedNewDownloads)
                {
                    // BC7 seulement si la source n'est pas déjà en local.
                    if (fileCache == null && confirmed && altHash != null)
                    {
                        replacementItem = new FileReplacementData { GamePaths = item.GamePaths, Hash = altHash };
                        fileCache = _fileCache.GetByHash(altHash, preferSubst: true);
                    }
                }
                else // AlwaysCompressed
                {
                    if (confirmed)
                    {
                        // On sait : s'il y a un alt on l'utilise (même si la source est en local -> gain VRAM), sinon source.
                        if (altHash != null)
                        {
                            replacementItem = new FileReplacementData { GamePaths = item.GamePaths, Hash = altHash };
                            fileCache = _fileCache.GetByHash(altHash, preferSubst: true);
                        }
                    }
                    else
                    {
                        if (fileCache != null)
                            locallyPresentFileSet[item.Hash] = 0;
                        fileCache = null;
                    }
                }

                if (fileCache != null)
                {
                    if (string.IsNullOrEmpty(Path.GetExtension(fileCache.ResolvedFilepath)))
                    {
                        hasMigrationChanges = true;
                        fileCache = _fileCache.MigrateToExtension(fileCache, replacementItem.GamePaths[0].Split(".")[^1]);
                    }

                    // Clé = gamePath + hash original ; valeur = fichier réel (source ou BC7 selon substitution).
                    foreach (var gamePath in item.GamePaths)
                    {
                        outputDict[(gamePath, item.Hash)] = fileCache.ResolvedFilepath;
                    }
                }
                else
                {
                    _logger.LogTrace("Missing file: {hash}", replacementItem.Hash);
                    missingFiles.Add(replacementItem);
                }
            });

            locallyPresentFiles = new HashSet<string>(locallyPresentFileSet.Keys, StringComparer.Ordinal);

            moddedDictionary = outputDict.ToDictionary(k => k.Key, k => k.Value);

            foreach (var item in charaData.FileReplacements.SelectMany(k => k.Value.Where(v => !string.IsNullOrEmpty(v.FileSwapPath))).ToList())
            {
                if (!GamePathPolicy.IsSafeGamePath(item.FileSwapPath))
                {
                    _logger.LogWarning("[BASE-{appBase}] File swap ignoré : cible non conforme", applicationBase);
                    continue;
                }

                foreach (var gamePath in item.GamePaths)
                {
                    _logger.LogTrace("[BASE-{appBase}] Adding file swap for {path}: {fileSwap}", applicationBase, gamePath, item.FileSwapPath);
                    moddedDictionary[(gamePath, null)] = item.FileSwapPath;
                }
            }
        }
        finally
        {
            if (hasMigrationChanges) _fileCache.Flush();
        }
        st.Stop();
        _logger.LogDebug("[BASE-{appBase}] ModdedPaths calculated in {time}ms, missing files: {count}, total files: {total}", applicationBase, st.ElapsedMilliseconds, missingFiles.Count, moddedDictionary.Keys.Count);

        return new Resolution([.. missingFiles], locallyPresentFiles, moddedDictionary);
    }
    
    private static bool CanHaveCompressedAlternate(string[] gamePaths)
    {
        foreach (string gamePath in gamePaths)
        {
            if (string.IsNullOrEmpty(gamePath)) continue;
            if (gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
                || gamePath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool HasMissingFiles(CharacterData data)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool usesAlternates = ComputeCompressedAlternateUsage() != TextureCompressionMode.AlwaysSourceQuality;
        foreach (var replacement in data.FileReplacements.SelectMany(k => k.Value))
        {
            if (!string.IsNullOrEmpty(replacement.FileSwapPath))
                continue;

            var hash = replacement.Hash;
            if (string.IsNullOrWhiteSpace(hash) || !seen.Add(hash))
                continue;

            if (IsOnDisk(hash))
                continue;

            if (usesAlternates
                && _compressedAlternateManager.TryGetCachedCompressedAlternate(hash, out var alternateHash)
                && alternateHash != null
                && IsOnDisk(alternateHash))
            {
                continue;
            }

            if (!_forbiddenTransfers.IsForbidden(hash))
                return true;
        }

        return false;
    }

    private bool IsOnDisk(string hash)
    {
        // preferSubst : avec TextureShrinkDeleteOriginal, seule la version réduite reste sur disque.
        var fileCache = _fileCache.GetByHash(hash, preferSubst: true);
        if (fileCache is null)
            return false;

        if (_fileCache.Exists(fileCache))
            return true;

        _fileCache.Remove(fileCache.Hash, fileCache.PrefixedFilePath);
        return false;
    }
}
