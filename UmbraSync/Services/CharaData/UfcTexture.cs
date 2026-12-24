using System.Buffers.Binary;

namespace UmbraSync.Services.CharaData;

public static class UfcTexture
{
    public const int HeaderSize = 80;
    public const int LightMaxDimension = 2048;

    private const uint TextureType2D = 0x800000;
    private const uint FormatA8R8G8B8 = 0x1450;
    private const uint FormatX8R8G8B8 = 0x1451;
    private const uint FormatBc7 = 0x6432;

    public static bool IsTexturePath(IEnumerable<string> gamePaths)
        => gamePaths.Any(p => p.EndsWith(".tex", StringComparison.OrdinalIgnoreCase));

    public static bool IsNormalMap(IEnumerable<string> gamePaths)
    {
        foreach (var path in gamePaths)
        {
            if (path.Contains("_n.", StringComparison.OrdinalIgnoreCase)
                || path.Contains("_norm", StringComparison.OrdinalIgnoreCase)
                || path.Contains("normal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsIndexMap(IEnumerable<string> gamePaths)
        => gamePaths.Any(p => p.Contains("_id.", StringComparison.OrdinalIgnoreCase));

    public static uint Format(ReadOnlySpan<byte> tex) => BinaryPrimitives.ReadUInt32LittleEndian(tex[4..]);
    public static int Width(ReadOnlySpan<byte> tex) => BinaryPrimitives.ReadUInt16LittleEndian(tex[8..]);
    public static int Height(ReadOnlySpan<byte> tex) => BinaryPrimitives.ReadUInt16LittleEndian(tex[10..]);
    private static int MipCount(ReadOnlySpan<byte> tex) => tex[14] & 0x7F;

    public static bool IsPlain2D(ReadOnlySpan<byte> tex)
        => tex.Length >= HeaderSize
           && (BinaryPrimitives.ReadUInt32LittleEndian(tex) & TextureType2D) != 0
           && BinaryPrimitives.ReadUInt16LittleEndian(tex[12..]) <= 1
           && tex[15] <= 1;

    public static bool IsBc7(ReadOnlySpan<byte> tex) => tex.Length >= HeaderSize && Format(tex) == FormatBc7;

    public static bool CanConvertToBc7(ReadOnlySpan<byte> tex)
        => CouldConvertToBc7(tex) && tex.Length >= HeaderSize + (long)Width(tex) * Height(tex) * 4;

    public static bool CouldConvertToBc7(ReadOnlySpan<byte> header)
    {
        if (!IsPlain2D(header)) return false;
        var format = Format(header);
        if (format != FormatA8R8G8B8 && format != FormatX8R8G8B8) return false;
        int width = Width(header), height = Height(header);
        return width >= 4 && height >= 4 && width % 4 == 0 && height % 4 == 0;
    }

    public static bool ExceedsLightSize(ReadOnlySpan<byte> tex) => Math.Max(Width(tex), Height(tex)) >= LightMaxDimension;

    public static bool CouldLighten(ReadOnlySpan<byte> header, bool normalMap)
    {
        if (!IsPlain2D(header)) return false;
        uint format = Format(header);
        if (ExceedsLightSize(header) && MipCount(header) >= 2 && BitsPerPixel(format) != 0) return true;
        return !normalMap && format is FormatA8R8G8B8 or FormatX8R8G8B8;
    }

    public static byte[]? DropTopMip(byte[] tex)
    {
        if (!IsPlain2D(tex)) return null;
        uint format = Format(tex);
        int mips = MipCount(tex);
        if (mips < 2 || BitsPerPixel(format) == 0) return null;

        int width = Width(tex), height = Height(tex);
        long start = HeaderSize + MipSize(format, width, height);
        var sizes = new long[mips - 1];
        for (int i = 0; i < sizes.Length; i++)
            sizes[i] = MipSize(format, width >> (i + 1), height >> (i + 1));

        long body = sizes.Sum();
        if (start + body > tex.Length) return null;

        var result = new byte[HeaderSize + body];
        Array.Copy(tex, result, HeaderSize);
        Array.Copy(tex, start, result, HeaderSize, body);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8), (ushort)Math.Max(1, width / 2));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(10), (ushort)Math.Max(1, height / 2));
        WriteMipLayout(result, sizes);
        return result;
    }

    private static void WriteMipLayout(byte[] tex, long[] sizes)
    {
        var span = tex.AsSpan();
        int count = sizes.Length;
        tex[14] = (byte)((tex[14] & 0x80) | count);

        long offset = HeaderSize;
        for (int i = 0; i < 13; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span[(28 + i * 4)..], i < count ? (uint)offset : 0u);
            if (i < count) offset += sizes[i];
        }

        for (int lod = 0; lod < 3; lod++)
            BinaryPrimitives.WriteUInt32LittleEndian(span[(16 + lod * 4)..], (uint)Math.Min(lod, count - 1));
    }

    private static bool IsBlockCompressed(uint format)
        => format is 0x3420 or 0x3430 or 0x3431 or 0x6120 or 0x6230 or 0x6432 or 0x6730;

    private static int BitsPerPixel(uint format) => format switch
    {
        0x1450 or 0x1451 => 32,
        0x1440 or 0x1441 => 16,
        0x1130 or 0x1131 => 8,
        0x3420 or 0x6120 => 4,
        0x3430 or 0x3431 or 0x6230 or 0x6432 or 0x6730 => 8,
        _ => 0,
    };

    private static long MipSize(uint format, int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (IsBlockCompressed(format))
            return (long)Math.Max(1, (width + 3) / 4) * Math.Max(1, (height + 3) / 4) * BitsPerPixel(format) * 2;
        return (long)width * height * BitsPerPixel(format) / 8;
    }
}
