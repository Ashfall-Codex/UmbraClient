using Microsoft.Extensions.Logging;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace UmbraSync.Services;

public sealed class HousingContentStore(ILogger logger, string directory, Func<bool> isEnabled)
{
    public const int Capacity = 50;
    public const int RetentionDays = 30;

    private const string FileExtension = ".bin";
    private const byte FormatVersion = 1;
    private const int MaxContentBytes = 256 * 1024 * 1024;

    private readonly Lock _gate = new();
    private int _generation;
    private int _usageRequested;
    private volatile UsageInfo? _usage;

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Header(int Revision, long ModifiedTicks, int Length, byte[] Checksum);

    public sealed record UsageInfo(int Count, long Bytes);

    public int Generation => Volatile.Read(ref _generation);

    public UsageInfo? Usage
    {
        get
        {
            if (Interlocked.Exchange(ref _usageRequested, 1) == 0) _ = Task.Run(Prune);
            return _usage;
        }
    }

    public byte[]? Read(string kind, Guid shareId, int revision, DateTime modifiedUtc)
    {
        if (!isEnabled()) return null;

        var path = PathFor(kind, shareId);
        lock (_gate)
        {
            try
            {
                if (!File.Exists(path)) return null;

                var content = ReadContent(path, revision, modifiedUtc);
                if (content != null)
                {
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                    logger.LogInformation("Contenu de logement {ShareId} repris du disque ({Kind}, {Bytes} octets)", shareId, kind, content.Length);
                    return content;
                }

                logger.LogInformation("Contenu de logement {ShareId} modifié ou illisible, copie sur disque supprimée ({Kind})", shareId, kind);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                logger.LogWarning(ex, "Copie sur disque du contenu de logement {ShareId} illisible, supprimée", shareId);
            }

            TryDelete(path);
        }

        RefreshUsage();
        return null;
    }

    public void Write(string kind, Guid shareId, int revision, DateTime modifiedUtc, byte[] content)
    {
        if (!isEnabled() || content.Length > MaxContentBytes) return;

        var path = PathFor(kind, shareId);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                WriteContent(temp, new Header(revision, modifiedUtc.Ticks, content.Length, SHA256.HashData(content)), content);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Impossible de garder le contenu de logement {ShareId} sur le disque", shareId);
                TryDelete(temp);
            }
        }

        Prune();
    }

    public void Remove(string kind, Guid shareId)
    {
        lock (_gate) TryDelete(PathFor(kind, shareId));
        RefreshUsage();
    }

    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        lock (_gate)
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
                logger.LogInformation("Contenus de logement gardés sur le disque supprimés");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Suppression des contenus de logement impossible");
            }
        }
        RefreshUsage();
    }

    public void Prune()
    {
        lock (_gate)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    var limit = DateTime.UtcNow.AddDays(-RetentionDays);
                    var files = new DirectoryInfo(directory).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
                    int kept = 0;
                    foreach (var file in files)
                    {
                        bool keep = string.Equals(file.Extension, FileExtension, StringComparison.OrdinalIgnoreCase)
                            && file.LastWriteTimeUtc >= limit && kept < Capacity;
                        if (keep) kept++;
                        else TryDelete(file.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Nettoyage des contenus de logement impossible");
            }
        }
        RefreshUsage();
    }

    private void RefreshUsage()
    {
        try
        {
            var files = Directory.Exists(directory) ? new DirectoryInfo(directory).GetFiles($"*{FileExtension}") : [];
            _usage = new UsageInfo(files.Length, files.Sum(f => f.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Taille des contenus de logement indisponible");
        }
    }

    private static byte[]? ReadContent(string path, int revision, DateTime modifiedUtc)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (reader.ReadByte() != FormatVersion) return null;

        var header = new Header(reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt32(), reader.ReadBytes(SHA256.HashSizeInBytes));
        if (header.Revision != revision || header.ModifiedTicks != modifiedUtc.Ticks || header.Length is < 0 or > MaxContentBytes) return null;

        var content = new byte[header.Length];
        using var compressed = new GZipStream(file, CompressionMode.Decompress);
        compressed.ReadExactly(content);
        return SHA256.HashData(content).AsSpan().SequenceEqual(header.Checksum) ? content : null;
    }

    private static void WriteContent(string path, Header header, byte[] content)
    {
        using var file = File.Create(path);
        using (var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(FormatVersion);
            writer.Write(header.Revision);
            writer.Write(header.ModifiedTicks);
            writer.Write(header.Length);
            writer.Write(header.Checksum);
        }
        using var compressed = new GZipStream(file, CompressionLevel.Fastest);
        compressed.Write(content);
    }

    private string PathFor(string kind, Guid shareId) => Path.Combine(directory, $"{kind}-{shareId:N}{FileExtension}");

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Suppression d'un contenu de logement impossible");
        }
    }
}
