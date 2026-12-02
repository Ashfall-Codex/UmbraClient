namespace UmbraSync.Services.CharaData.Models;

public static class McdfLimits
{
    public const int MaxHeaderLength = 16 * 1024 * 1024;
    public const int MaxFileLength = 512 * 1024 * 1024;
    private const long MaxLz4Ratio = 255;

    public static long Budget(long compressedLength)
    {
        if (compressedLength <= 0)
            return 0;
        return compressedLength > long.MaxValue / MaxLz4Ratio ? long.MaxValue : compressedLength * MaxLz4Ratio;
    }

    public static int CheckHeaderLength(int declared, long budget = long.MaxValue)
        => Check(declared, MaxHeaderLength, budget, "header");

    public static int CheckFileLength(int declared, long budget)
        => Check(declared, MaxFileLength, budget, "file");

    private static int Check(int declared, int max, long budget, string what)
    {
        if (declared < 0 || declared > max || declared > budget)
            throw new InvalidDataException($"MCDF {what} length {declared} is out of bounds");
        return declared;
    }

    public static void CheckChunks(string path)
    {
        using FileStream stream = File.OpenRead(path);
        long length = stream.Length;
        while (stream.Position < length)
        {
            ulong flags = ReadVarInt(stream);
            int original = unchecked((int)ReadVarInt(stream));
            int compressed = (flags & 1) != 0 ? unchecked((int)ReadVarInt(stream)) : original;
            if (original < 0 || original > MaxFileLength || compressed < 0 || compressed > original
                || compressed > length - stream.Position || original > compressed * MaxLz4Ratio)
                throw new InvalidDataException("MCDF chunk length is out of bounds");
            stream.Position += compressed;
        }
    }

    private static ulong ReadVarInt(Stream stream)
    {
        ulong result = 0;
        int shift = 0;
        int b;
        do
        {
            b = stream.ReadByte();
            if (b < 0)
                throw new InvalidDataException("MCDF chunk header is truncated");
            result += (ulong)(b & 0x7F) << shift;
            shift += 7;
        }
        while ((b & 0x80) != 0 && shift < 64);
        return result;
    }
}
