using Microsoft.Extensions.Logging;
using UmbraSync.API.Data;
using UmbraSync.FileCache;
using UmbraSync.Services.CharaData;
using UmbraSync.Services.CharaData.Models;
using UmbraSync.Utils;

namespace UmbraSync.Modules.Housing.Services;

public sealed record LightNpcs(IReadOnlyList<HousingNpcEntry> Entries, List<string>? LightTextures,
    IReadOnlyDictionary<(string Hash, bool NormalMap), FileHashes?> Converted);

public sealed class NpcTextureLightener : IDisposable
{
    private const string TextureExtension = "tex";
    private const int SaveEvery = 16;

    private readonly ILogger<NpcTextureLightener> _logger;
    private readonly FileCacheManager _fileCacheManager;
    private readonly UfcTextureOptimizer _optimizer;
    private readonly NpcLightTextureMemory _memory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetime;
    private bool _disposed;

    public NpcTextureLightener(ILogger<NpcTextureLightener> logger, FileCacheManager fileCacheManager,
        UfcTextureOptimizer optimizer, NpcLightTextureMemory memory)
    {
        _logger = logger;
        _fileCacheManager = fileCacheManager;
        _optimizer = optimizer;
        _memory = memory;
        _lifetime = _lifetimeCts.Token;
    }

    public async Task<LightNpcs> LightenAsync(IReadOnlyList<HousingNpcEntry> entries, IReadOnlyCollection<string>? knownLight,
        bool playerOnly, Action<UfcProgress> progress, CancellationToken token, LightNpcs? previous = null)
    {
        var copies = entries.Select(StageNpcTransform.Clone).ToList();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime);
        return await Task.Run(() => LightenCopiesAsync(copies, knownLight, playerOnly, progress, previous, linked.Token), linked.Token).ConfigureAwait(false);
    }

    public async Task<List<string>?> LightenModsAsync(IReadOnlyList<StageShareModRef> mods, IReadOnlySet<string> untouched, Action<UfcProgress> progress, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime);
        return await Task.Run(async () =>
        {
            var files = NpcTextureRules.Files(mods, untouched);
            var (light, _) = await LightenFilesAsync(files, null, progress, null, linked.Token).ConfigureAwait(false);
            NpcTextureRules.Replace(mods, untouched, light, SizeOf);
            var produced = light.Values.Select(l => l.Sha1).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return NpcTextureRules.Marks(NpcTextureRules.Files(mods), hash => produced.Contains(hash) || _memory.IsLight(hash));
        }, linked.Token).ConfigureAwait(false);
    }

    public void RememberLight(StageSharePlaintextV1 content)
    {
        var marked = content.GetLightMarks().Where(hash => !_memory.IsLight(hash)).ToList();
        if (marked.Count == 0) return;
        foreach (string hash in marked) _memory.Remember(hash, normalMap: false, hash);
        _memory.Save();
    }

    private long? SizeOf(string hash)
    {
        try
        {
            string? path = _fileCacheManager.GetFileCacheByHash(hash)?.ResolvedFilepath;
            return path != null && File.Exists(path) ? new FileInfo(path).Length : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Taille de la texture allégée {Hash} illisible", hash);
            return null;
        }
    }

    private async Task<LightNpcs> LightenCopiesAsync(List<HousingNpcEntry> copies, IReadOnlyCollection<string>? knownLight,
        bool playerOnly, Action<UfcProgress> progress, LightNpcs? previous, CancellationToken token)
    {
        var marked = new HashSet<string>(knownLight ?? [], StringComparer.OrdinalIgnoreCase);
        var (light, converted) = await LightenFilesAsync(NpcTextureRules.Files(copies, playerOnly), marked, progress, previous?.Converted, token).ConfigureAwait(false);
        NpcTextureRules.Replace(copies, playerOnly, light);
        marked.UnionWith(light.Values.Select(l => l.Sha1));
        return new LightNpcs(copies, NpcTextureRules.Marks(NpcTextureRules.Files(copies, playerOnly), hash => marked.Contains(hash) || _memory.IsLight(hash)), converted);
    }

    private async Task<(Dictionary<string, FileHashes> Light, Dictionary<(string Hash, bool NormalMap), FileHashes?> Converted)> LightenFilesAsync(
        IEnumerable<FileReplacementData> files, IReadOnlySet<string>? marked, Action<UfcProgress> progress,
        IReadOnlyDictionary<(string Hash, bool NormalMap), FileHashes?>? previous, CancellationToken token)
    {
        var light = new Dictionary<string, FileHashes>(StringComparer.OrdinalIgnoreCase);
        var converted = previous == null ? [] : new Dictionary<(string Hash, bool NormalMap), FileHashes?>(previous);
        var pending = new List<NpcTexture>();

        string workDir = Path.Combine(Path.GetTempPath(), "umbra_tex_" + Guid.NewGuid().ToString("N"));
        int failed = 0;
        try
        {
            foreach (var texture in NpcTextureRules.Select(files, _memory.IsLight, hash => marked?.Contains(hash) == true))
            {
                token.ThrowIfCancellationRequested();
                if (converted.TryGetValue((texture.Hash, texture.NormalMap), out var known) || TryReuse(texture, out known))
                {
                    if (known is { } reused) light[texture.Hash] = reused;
                }
                else if (NeedsWork(texture))
                {
                    pending.Add(texture);
                }
            }

            for (int i = 0; i < pending.Count; i++)
            {
                progress(new UfcProgress(i + 1, pending.Count));
                var (stored, complete) = await LightenAsync(pending[i], workDir, token).ConfigureAwait(false);
                converted[(pending[i].Hash, pending[i].NormalMap)] = stored;
                if (stored is { } lighter) light[pending[i].Hash] = lighter;
                if (!complete) failed++;
                if ((i + 1) % SaveEvery == 0) _memory.Save();
            }
        }
        finally
        {
            _memory.Save();
            TryDeleteDirectory(workDir);
        }

        if (failed > 0) _logger.LogWarning("Textures de mods : {Count} allègement(s) incomplet(s)", failed);
        if (previous == null || pending.Count > 0)
            _logger.LogInformation("Textures de mods : {Light} allégée(s), dont {Converted} traitée(s) à l'instant", light.Count, pending.Count);

        return (light, converted);
    }

    private bool TryReuse(NpcTexture texture, out FileHashes? light)
        => NpcTextureRules.TryReuse(texture, _memory, Resolve, IsLocal, out light);

    private bool IsLocal(string hash)
    {
        try
        {
            return _fileCacheManager.GetFileCacheByHash(hash) != null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Présence de la texture {Hash} indéterminée", hash);
            return true;
        }
    }

    private FileHashes? Resolve(string hash)
    {
        try
        {
            var cached = _fileCacheManager.GetFileCacheByHash(hash);
            if (cached == null) return null;
            _fileCacheManager.MarkUsed(cached);
            return new FileHashes(cached.Hash, _fileCacheManager.GetOrComputeBlake3(cached, out _) ?? string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Texture allégée {Hash} illisible", hash);
            return null;
        }
    }

    private bool NeedsWork(NpcTexture texture)
    {
        try
        {
            string? path = _fileCacheManager.GetFileCacheByHash(texture.Hash)?.ResolvedFilepath;
            if (path == null) return false;

            var header = new byte[UfcTexture.HeaderSize];
            int read;
            using (var stream = File.OpenRead(path))
                read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (NpcTextureRules.CouldLighten(texture, header.AsSpan(0, read))) return true;

            _memory.Remember(texture.Hash, texture.NormalMap, light: null);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Texture {Hash} illisible, envoyée telle quelle", texture.Hash);
            return false;
        }
    }

    private async Task<(FileHashes? Light, bool Complete)> LightenAsync(NpcTexture texture, string workDir, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (TryReuse(texture, out var known)) return (known, true);

            string? path = _fileCacheManager.GetFileCacheByHash(texture.Hash)?.ResolvedFilepath;
            if (path == null) return (null, false);

            Directory.CreateDirectory(workDir);
            byte[] original = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            var quality = texture.Reduced ? UfcQuality.Standard : UfcQuality.Light;
            var result = await _optimizer.OptimizeAsync(original, texture.GamePaths, quality, workDir, token).ConfigureAwait(false);
            FileHashes? light = null;
            if (!ReferenceEquals(result.Content, original))
            {
                light = Store(result.Content);
                if (light == null) return (null, false);
            }

            if (result.Complete) _memory.Remember(texture.Hash, texture.NormalMap, light?.Sha1);
            return (light, result.Complete);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Allègement de la texture {Hash} impossible, envoyée telle quelle", texture.Hash);
            return (null, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private FileHashes? Store(byte[] content)
    {
        var hashes = Crypto.GetHashes(content);
        if (Resolve(hashes.Sha1) != null) return hashes;

        string target = _fileCacheManager.GetCacheFilePath(hashes.Sha1, TextureExtension);
        string temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }

        var entry = _fileCacheManager.CreateCacheEntry(target, hashes.Sha1, hashes.Blake3);
        if (entry == null || !string.Equals(entry.Hash, hashes.Sha1, StringComparison.OrdinalIgnoreCase)) return null;
        _fileCacheManager.MarkUsed(entry);
        return hashes;
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Suppression d'un fichier temporaire de texture impossible");
        }
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Suppression du dossier temporaire des textures impossible");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _lifetimeCts.Cancel();
            _lifetimeCts.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Arrêt de l'allègement des textures en échec");
        }
    }
}
