using System.Buffers;
using System.Collections.Concurrent;

namespace UmbraSync.WebAPI.Files;

public static class DecompressionGuard
{
    public const long MaxDecompressedFileBytes = 1850L * 1024 * 1024;
    private const int BufferSize = 65536;
    private const int MaxRejectedHashes = 4096;
    private static readonly ConcurrentDictionary<string, byte> RejectedHashes = new(StringComparer.OrdinalIgnoreCase);

    public sealed class LimitExceededException(long limitBytes)
        : Exception("Decompressed size exceeds the allowed limit")
    {
        public long LimitBytes { get; } = limitBytes;
    }

    public static long Copy(Stream source, Stream destination, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                int read = source.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    break;

                if (read > maxBytes - total)
                    throw new LimitExceededException(maxBytes);

                destination.Write(buffer, 0, read);
                total += read;
            }

            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static bool IsRejected(string? hash)
        => !string.IsNullOrEmpty(hash) && RejectedHashes.ContainsKey(hash);

    public static void MarkRejected(string? hash)
    {
        if (string.IsNullOrEmpty(hash))
            return;

        if (RejectedHashes.Count >= MaxRejectedHashes)
            RejectedHashes.Clear();

        RejectedHashes[hash] = 0;
    }
}
