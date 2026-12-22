using Dalamud.Game.ClientState.Objects.SubKinds;
using K4os.Compression.LZ4.Legacy;
using Microsoft.Extensions.Logging;
using UmbraSync.Interop.Ipc;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Enum;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.FileCache;
using UmbraSync.PlayerData.Factories;
using UmbraSync.PlayerData.Handlers;
using UmbraSync.Services.CharaData.Models;
using UmbraSync.Utils;
using UmbraSync.WebAPI.Files;

namespace UmbraSync.Services.CharaData;

public sealed class CharaDataFileHandler(
    ILogger<CharaDataFileHandler> logger,
    FileDownloadManagerFactory fileDownloadManagerFactory,
    FileUploadManager fileUploadManager,
    FileCacheManager fileCacheManager,
    DalamudUtilService dalamudUtilService,
    GameObjectHandlerFactory gameObjectHandlerFactory,
    PlayerDataFactory playerDataFactory,
    IpcManager ipcManager)
    : IDisposable
{
    private const int UfcLightMaxDimension = 2048;

    private readonly DalamudUtilService _dalamudUtilService = dalamudUtilService;
    private readonly FileCacheManager _fileCacheManager = fileCacheManager;
    private readonly FileDownloadManager _fileDownloadManager = fileDownloadManagerFactory.Create();
    private readonly FileUploadManager _fileUploadManager = fileUploadManager;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory = gameObjectHandlerFactory;
    private readonly IpcManager _ipcManager = ipcManager;
    private readonly ILogger<CharaDataFileHandler> _logger = logger;
    private readonly MareCharaFileDataFactory _mareCharaFileDataFactory = new(fileCacheManager);
    private readonly PlayerDataFactory _playerDataFactory = playerDataFactory;
    private readonly string _extractionPrefix = "mare_" + Guid.NewGuid().ToString("N")[..12] + "_";
    private int _globalFileCounter = 0;

    public void ComputeMissingFiles(CharaDataDownloadDto charaDataDownloadDto, out Dictionary<string, string> modPaths, out List<FileReplacementData> missingFiles)
    {
        modPaths = [];
        missingFiles = [];
        foreach (var file in GamePathPolicy.SafeFiles(charaDataDownloadDto.FileGamePaths, _logger))
        {
            var localCacheFile = _fileCacheManager.GetFileCacheByHash(file.HashOrFileSwap);
            if (localCacheFile == null)
            {
                var existingFile = missingFiles.Find(f => string.Equals(f.Hash, file.HashOrFileSwap, StringComparison.Ordinal));
                if (existingFile == null)
                {
                    missingFiles.Add(new FileReplacementData()
                    {
                        Hash = file.HashOrFileSwap,
                        GamePaths = [file.GamePath]
                    });
                }
                else
                {
                    existingFile.GamePaths = existingFile.GamePaths.Concat([file.GamePath]).ToArray();
                }
            }
            else
            {
                modPaths[file.GamePath] = localCacheFile.ResolvedFilepath;
            }
        }

        foreach (var swap in GamePathPolicy.SafeSwaps(charaDataDownloadDto.FileSwaps, _logger))
        {
            modPaths[swap.GamePath] = swap.HashOrFileSwap;
        }
    }

    public async Task<CharacterData?> CreatePlayerData()
    {
        var chara = await _dalamudUtilService.GetPlayerCharacterAsync().ConfigureAwait(false);
        if (chara == null)
            return null;
        if (_dalamudUtilService.IsInGpose)
        {
            var charaName = await _dalamudUtilService.RunOnFrameworkThread(() => chara.Name.TextValue).ConfigureAwait(false);
            chara = (IPlayerCharacter?)(await _dalamudUtilService.GetGposeCharacterFromObjectTableByNameAsync(charaName, _dalamudUtilService.IsInGpose).ConfigureAwait(false));
        }

        if (chara == null)
            return null;

        var charaIndex = await _dalamudUtilService.RunOnFrameworkThread(() => chara.ObjectIndex).ConfigureAwait(false);

        using var tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player,
                        () => _dalamudUtilService.GetCharacterFromObjectTableByIndex(charaIndex)?.Address ?? IntPtr.Zero, isWatched: false).ConfigureAwait(false);
        PlayerData.Data.CharacterData newCdata = new();
        await _playerDataFactory.BuildCharacterData(newCdata, tempHandler, CancellationToken.None).ConfigureAwait(false);
        if (newCdata.FileReplacements.TryGetValue(ObjectKind.Player, out var playerData))
        {
            foreach (var data in playerData.Select(g => g.GamePaths))
            {
                data.RemoveWhere(g => g.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)
                    || g.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase)
                    || g.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
                    || (g.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/weapon/", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/equipment/", StringComparison.OrdinalIgnoreCase))
                    || (g.EndsWith(".atex", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/weapon/", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/equipment/", StringComparison.OrdinalIgnoreCase)));
            }

            playerData.RemoveWhere(g => g.GamePaths.Count == 0);
        }

        return newCdata.ToAPI();
    }

    public void Dispose()
    {
        _fileDownloadManager.Dispose();
    }

    public async Task DownloadFilesAsync(GameObjectHandler tempHandler, List<FileReplacementData> missingFiles, Dictionary<string, string> modPaths, CancellationToken token)
    {
        await _fileDownloadManager.InitiateDownloadList(tempHandler, missingFiles, UmbraSync.MareConfiguration.Models.TextureCompressionMode.AlwaysSourceQuality, new HashSet<string>(StringComparer.Ordinal), token).ConfigureAwait(false);
        await _fileDownloadManager.DownloadFiles(tempHandler, missingFiles, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        foreach (var file in missingFiles.SelectMany(m => m.GamePaths, (FileEntry, GamePath) => (FileEntry.Hash, GamePath)))
        {
            var localFile = _fileCacheManager.GetFileCacheByHash(file.Hash)?.ResolvedFilepath;
            if (localFile == null)
            {
                throw new FileNotFoundException("File not found locally.");
            }
            modPaths[file.GamePath] = localFile;
        }
    }

    public static Task<UfcBlock?> ReadUfcBlockAsync(string filePath)
    {
        return Task.Run(() =>
        {
            var header = ReadHeader(filePath) ?? throw new InvalidDataException("Unsupported MCDF version");
            return header.CharaFileData.Ufc;
        });
    }

    private static MareCharaFileHeader? ReadHeader(string filePath)
    {
        using var unwrapped = File.OpenRead(filePath);
        using var lz4Stream = new LZ4Stream(unwrapped, LZ4StreamMode.Decompress, LZ4StreamFlags.HighCompression);
        using var reader = new BinaryReader(lz4Stream);
        return MareCharaFileHeader.FromBinaryReader(filePath, reader);
    }

    public Task<(MareCharaFileHeader loadedCharaFile, long expectedLength)> LoadCharaFileHeader(string filePath)
    {
        try
        {
            var loadedCharaFile = ReadHeader(filePath);

            _logger.LogInformation("Read Mare Chara File");
            _logger.LogInformation("Version: {ver}", (loadedCharaFile?.Version ?? -1));
            _logger.LogInformation("Chemins non conformes ignorés : {count}", loadedCharaFile?.RejectedPathCount ?? 0);
            long expectedLength = 0;
            if (loadedCharaFile != null)
            {
                _logger.LogTrace("Data");
                foreach (var item in loadedCharaFile.CharaFileData.FileSwaps)
                {
                    foreach (var gamePath in item.GamePaths)
                    {
                        _logger.LogTrace("Swap: {gamePath} => {fileSwapPath}", gamePath, item.FileSwapPath);
                    }
                }

                var itemNr = 0;
                foreach (var item in loadedCharaFile.CharaFileData.Files)
                {
                    itemNr++;
                    expectedLength += item.Length;
                    foreach (var gamePath in item.GamePaths)
                    {
                        _logger.LogTrace("File {itemNr}: {gamePath} = {len}", itemNr, gamePath, item.Length.ToByteString());
                    }
                }

                _logger.LogInformation("Expected length: {expected}", expectedLength.ToByteString());
            }
            else
            {
                throw new InvalidOperationException("MCDF Header was null");
            }
            return Task.FromResult((loadedCharaFile, expectedLength));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not parse MCDF header of file {file}", filePath);
            throw new InvalidOperationException($"Could not parse MCDF header of file {filePath}", ex);
        }
    }

    public Dictionary<string, string> McdfExtractFiles(MareCharaFileHeader? charaFileHeader, long expectedLength, List<string> extractedFiles)
    {
        if (charaFileHeader == null) return [];

        using var lz4Stream = new LZ4Stream(File.OpenRead(charaFileHeader.FilePath), LZ4StreamMode.Decompress, LZ4StreamFlags.HighCompression);
        McdfLimits.CheckChunks(charaFileHeader.FilePath);
        using var reader = new BinaryReader(lz4Stream);
        MareCharaFileHeader.AdvanceReaderToData(reader);

        long totalRead = 0;
        var ufc = charaFileHeader.CharaFileData.Ufc;
        Dictionary<string, string> gamePathToFilePath = new(StringComparer.Ordinal);
        foreach (var fileData in charaFileHeader.CharaFileData.Files)
        {
            var fileName = Path.Combine(_fileCacheManager.CacheFolder, _extractionPrefix + _globalFileCounter++ + ".tmp");
            extractedFiles.Add(fileName);
            var length = fileData.Length;
            var bufferSize = length;
            using var fs = File.OpenWrite(fileName);
            using var wr = new BinaryWriter(fs);
            _logger.LogTrace("Reading {length} of {fileName}", length.ToByteString(), fileName);
            var buffer = reader.ReadBytes(bufferSize);
            wr.Write(buffer);
            wr.Flush();
            wr.Close();
            if (buffer.Length == 0) throw new EndOfStreamException("Unexpected EOF");
            if (ufc?.GetExpectedBlake3(fileData.Hash) is { } expectedBlake3
                && !string.Equals(Crypto.GetBlake3Hash(buffer), expectedBlake3, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"UFC file {fileData.Hash} failed BLAKE3 verification");
            }
            foreach (var path in fileData.GamePaths)
            {
                gamePathToFilePath[path] = fileName;
                _logger.LogTrace("{path} => {fileName} [{hash}]", path, fileName, fileData.Hash);
            }
            totalRead += length;
            _logger.LogTrace("Read {read}/{expected} bytes", totalRead.ToByteString(), expectedLength.ToByteString());
        }

        return gamePathToFilePath;
    }

    public async Task UpdateCharaDataAsync(CharaDataExtendedUpdateDto updateDto)
    {
        var data = await CreatePlayerData().ConfigureAwait(false);

        if (data != null)
        {
            var hasGlamourerData = data.GlamourerData.TryGetValue(ObjectKind.Player, out var playerDataString);
            if (!hasGlamourerData) updateDto.GlamourerData = null;
            else updateDto.GlamourerData = playerDataString;

            var hasCustomizeData = data.CustomizePlusData.TryGetValue(ObjectKind.Player, out var customizeDataString);
            if (!hasCustomizeData) updateDto.CustomizeData = null;
            else updateDto.CustomizeData = customizeDataString;

            updateDto.ManipulationData = data.ManipulationData;

            var hasFiles = data.FileReplacements.TryGetValue(ObjectKind.Player, out var fileReplacements);
            if (!hasFiles)
            {
                updateDto.FileGamePaths = [];
                updateDto.FileSwaps = [];
            }
            else
            {
                updateDto.FileGamePaths = [.. fileReplacements!.Where(u => string.IsNullOrEmpty(u.FileSwapPath)).SelectMany(u => u.GamePaths, (file, path) => new GamePathEntry(file.Hash, path))];
                updateDto.FileSwaps = [.. fileReplacements!.Where(u => !string.IsNullOrEmpty(u.FileSwapPath)).SelectMany(u => u.GamePaths, (file, path) => new GamePathEntry(file.FileSwapPath, path))];
            }
        }
    }

    internal async Task<bool> SaveCharaFileAsync(string description, string filePath, UfcQuality quality,
        Action<UfcProgress> progress, CancellationToken token)
    {
        var tempFilePath = filePath + ".tmp";
        var workDir = Path.Combine(Path.GetTempPath(), "umbra_ufc_" + Guid.NewGuid().ToString("N"));

        try
        {
            var data = await CreatePlayerData().ConfigureAwait(false);
            if (data == null) return false;

            var mareCharaFileData = _mareCharaFileDataFactory.Create(description, data);
            var entries = await BuildUfcEntriesAsync(mareCharaFileData.Files, quality, workDir, progress, token).ConfigureAwait(false);

            mareCharaFileData.Files = [.. entries.Select(e => new MareCharaFileData.FileData(e.GamePaths, e.Length, e.Hash))];
            mareCharaFileData.Ufc = new UfcBlock
            {
                Generator = "UmbraSync " + Constants.PluginVersion + "." + Constants.PluginBuild,
                CreatedAt = DateTimeOffset.UtcNow,
                Quality = quality.ToString(),
                HeelsData = UfcHeels.KeepOffsetOnly(data.HeelsData),
                HonorificData = data.HonorificData ?? string.Empty,
                MoodlesData = data.MoodlesData ?? string.Empty,
                Files = entries.ToDictionary(e => e.Hash, UfcFileInfo? (e) => new UfcFileInfo { Blake3 = e.Blake3, Source = e.Source }, StringComparer.OrdinalIgnoreCase),
            };

            MareCharaFileHeader output = new(MareCharaFileHeader.CurrentVersion, mareCharaFileData);

            progress(default);
            var fs = new FileStream(tempFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            await using (fs.ConfigureAwait(false))
            {
                using var lz4 = new LZ4Stream(fs, LZ4StreamMode.Compress, LZ4StreamFlags.HighCompression);
                using var writer = new BinaryWriter(lz4);
                output.WriteToStream(writer);

                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    var bytes = await File.ReadAllBytesAsync(entry.ContentPath, token).ConfigureAwait(false);
                    if (bytes.Length != entry.Length)
                        throw new InvalidDataException($"File {entry.Hash} changed while exporting");
                    writer.Write(bytes);
                }

                writer.Flush();
                await lz4.FlushAsync(token).ConfigureAwait(false);
                await fs.FlushAsync(token).ConfigureAwait(false);
            }

            File.Move(tempFilePath, filePath, true);
            _logger.LogInformation("Saved UFC ({quality}): {count} files, {size}", quality, entries.Count, new FileInfo(filePath).Length.ToByteString());
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failure Saving Mare Chara File, deleting output");
            TryDeleteFile(tempFilePath);
            return false;
        }
        finally
        {
            TryDeleteDirectory(workDir);
        }
    }

    private sealed record UfcEntry(string[] GamePaths, string Hash, int Length, string Blake3, string? Source, string ContentPath);

    private async Task<List<UfcEntry>> BuildUfcEntriesAsync(List<MareCharaFileData.FileData> files, UfcQuality quality, string workDir,
        Action<UfcProgress> progress, CancellationToken token)
    {
        Directory.CreateDirectory(workDir);
        int textureCount = quality == UfcQuality.Original ? 0 : files.Count(f => UfcTexture.IsTexturePath(f.GamePaths));
        int textureIndex = 0;
        var entries = new List<UfcEntry>();
        var indexByHash = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var cachePath = _fileCacheManager.GetFileCacheByHash(file.Hash)?.ResolvedFilepath
                ?? throw new FileNotFoundException("File missing from cache", file.Hash);
            var gamePaths = file.GamePaths.ToArray();
            var original = await File.ReadAllBytesAsync(cachePath, token).ConfigureAwait(false);
            var content = original;

            if (quality != UfcQuality.Original && UfcTexture.IsTexturePath(gamePaths))
            {
                progress(new UfcProgress(++textureIndex, textureCount));
                content = await OptimizeTextureAsync(original, gamePaths, quality, workDir, token).ConfigureAwait(false);
            }

            string hash = file.Hash;
            string? source = null;
            string contentPath = cachePath;
            if (!ReferenceEquals(content, original))
            {
                hash = Crypto.GetHashes(content).Sha1;
                source = file.Hash;
                contentPath = Path.Combine(workDir, hash + ".tex");
                await File.WriteAllBytesAsync(contentPath, content, token).ConfigureAwait(false);
            }

            if (content.Length == 0) continue;

            if (indexByHash.TryGetValue(hash, out var existingIndex))
            {
                var existing = entries[existingIndex];
                entries[existingIndex] = existing with { GamePaths = [.. existing.GamePaths.Union(gamePaths, StringComparer.OrdinalIgnoreCase)] };
                continue;
            }

            indexByHash[hash] = entries.Count;
            entries.Add(new UfcEntry(gamePaths, hash, content.Length, Crypto.GetBlake3Hash(content), source, contentPath));
        }

        return entries;
    }

    private async Task<byte[]> OptimizeTextureAsync(byte[] tex, string[] gamePaths, UfcQuality quality, string workDir, CancellationToken token)
    {
        if (!UfcTexture.IsPlain2D(tex) || UfcTexture.IsIndexMap(gamePaths)) return tex;

        var result = tex;
        if (quality == UfcQuality.Light && Math.Max(UfcTexture.Width(result), UfcTexture.Height(result)) >= UfcLightMaxDimension)
        {
            result = UfcTexture.DropTopMip(result) ?? result;
        }

        if (UfcTexture.IsNormalMap(gamePaths) || !UfcTexture.CanConvertToBc7(result) || !_ipcManager.Penumbra.APIAvailable)
            return result;

        var id = Guid.NewGuid().ToString("N");
        var inputPath = Path.Combine(workDir, id + ".in.tex");
        var outputPath = Path.Combine(workDir, id + ".out.tex");
        try
        {
            await File.WriteAllBytesAsync(inputPath, result, token).ConfigureAwait(false);
            if (!await _ipcManager.Penumbra.ConvertTextureToBc7Async(_logger, inputPath, outputPath).ConfigureAwait(false))
                return result;

            var converted = await File.ReadAllBytesAsync(outputPath, token).ConfigureAwait(false);
            return UfcTexture.IsBc7(converted) && converted.Length < result.Length ? converted : result;
        }
        finally
        {
            TryDeleteFile(inputPath);
            TryDeleteFile(outputPath);
        }
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not delete {path}", path);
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
            _logger.LogDebug(ex, "Could not delete {path}", path);
        }
    }

    internal async Task<byte[]?> CreateCharaFileBytesAsync(string description, UfcQuality quality, Action<UfcProgress> progress, CancellationToken token)
    {
        var tempFilePath = Path.Combine(Path.GetTempPath(), "umbra_mcdfshare_" + Guid.NewGuid().ToString("N") + ".mcdf");
        try
        {
            if (!await SaveCharaFileAsync(description, tempFilePath, quality, progress, token).ConfigureAwait(false)) return null;
            token.ThrowIfCancellationRequested();
            return await File.ReadAllBytesAsync(tempFilePath, token).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(tempFilePath))
                {
                    File.Delete(tempFilePath);
                }
            }
            catch
            {
                // ignored
            }
        }
    }

    internal async Task<List<string>> UploadFiles(List<string> fileList, ValueProgress<string> uploadProgress, CancellationToken token)
    {
        return await _fileUploadManager.UploadFiles(fileList, uploadProgress, token).ConfigureAwait(false);
    }
}