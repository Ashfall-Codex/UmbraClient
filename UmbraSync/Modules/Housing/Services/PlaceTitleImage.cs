using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace UmbraSync.Modules.Housing.Services;

public static class PlaceTitleImage
{
    public const int Width = 2048;
    public const int Height = 340;
    private const int Channels = 4;
    private const int LanczosRadius = 3;

    private static readonly LineStyle RegionStyle = new(0, 128, 39f, 85f, 25.5f, 10f, 1500f, 0.44f, 0.118f, 3.5f, 1.17f, Underlined: true);
    private static readonly LineStyle NameStyle = new(72, 256, 90f, 165f, -1.6f, -3.5f, 1960f, 0.52f, 0.098f, 4.5f, 1.06f, Underlined: false);
    private static readonly Vector3 GlowColor = new(0.224f, 0.173f, 0.161f);
    private static readonly Vector3 InnerGlowColor = new(0.36f, 0.21f, 0.10f);
    private static readonly Vector3 UnderlineColor = new(0.80f, 0.75f, 0.62f);
    private static readonly Vector3 FaceTint = new(0.86f, 0.82f, 0.72f);
    private static readonly Vector3 ShadeStrength = new(0.82f, 0.98f, 1.18f);

    private static readonly (float At, Vector3 Color)[] Gold =
    [
        (0f, new Vector3(0.93f, 0.88f, 0.76f)),
        (0.18f, new Vector3(0.74f, 0.62f, 0.43f)),
        (0.45f, new Vector3(0.67f, 0.56f, 0.38f)),
        (0.68f, new Vector3(0.60f, 0.48f, 0.28f)),
        (0.88f, new Vector3(0.68f, 0.58f, 0.34f)),
        (1f, new Vector3(0.58f, 0.46f, 0.21f)),
    ];

    private sealed record LineStyle(int Top, int Rows, float CapHeight, float Baseline, float LetterSpacing, float WordSpacing, float MaxWidth, float Threshold,
        float GlowSpread, float GlowGain, float Shine, bool Underlined);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Layer(float[] Values, int Columns, int Rows);

    public sealed record Line(PlaceTitleFont Font, string Text);

    public static byte[] Render(Line? region, Line name, CancellationToken token = default)
    {
        byte[] image = new byte[Width * Height * Channels];
        for (int i = 0; i < image.Length; i += Channels)
        {
            image[i] = ToByte(GlowColor.X);
            image[i + 1] = ToByte(GlowColor.Y);
            image[i + 2] = ToByte(GlowColor.Z);
        }
        if (region != null) DrawLine(image, region, RegionStyle, token);
        DrawLine(image, name, NameStyle, token);
        return image;
    }

    private static void DrawLine(byte[] image, Line line, LineStyle style, CancellationToken token)
    {
        var font = line.Font;
        var glyphs = font.Arrange(line.Text, style.LetterSpacing, style.WordSpacing, out float textWidth);
        if (glyphs.Count == 0) return;

        float scale = MathF.Min(style.CapHeight / font.CapHeight, style.MaxWidth / textWidth);
        float cap = font.CapHeight * scale;
        int width = Math.Min(Width, 2 * (int)MathF.Ceiling((textWidth * scale + cap) / 2f));
        var letters = DrawGlyphs(font, glyphs, new Layer(new float[width * style.Rows], width, style.Rows), (width - textWidth * scale) / 2f, scale, style);
        token.ThrowIfCancellationRequested();

        var underline = style.Underlined ? DrawUnderline(letters, style) : null;
        var solid = underline == null ? letters : letters with { Values = Merge(letters.Values, underline) };
        var glow = Blur(solid, cap * style.GlowSpread);
        token.ThrowIfCancellationRequested();
        var fine = Blur(letters, cap * 0.012f);
        var broad = Blur(letters, cap * 0.034f);
        token.ThrowIfCancellationRequested();

        int left = (Width - width) / 2;
        for (int y = 1; y < style.Rows - 1; y++)
        {
            for (int x = 1; x < width - 1; x++)
            {
                int at = y * width + x;
                float halo = MathF.Min(1f, glow.Values[at] * style.GlowGain);
                float face = solid.Values[at];
                float alpha = face + halo * (1f - face);
                if (alpha <= 0f) continue;

                var color = underline != null && underline[at] > 0f
                    ? UnderlineColor
                    : Engrave((y - style.Baseline + cap) / cap, (Slope(fine, at) * 0.018f + Slope(broad, at) * 0.046f) * cap) * style.Shine;
                var glowColor = Vector3.Lerp(GlowColor, InnerGlowColor, MathF.Min(1f, broad.Values[at] * 1.6f));
                Blend(image, left + x, style.Top + y, (color * face + glowColor * (halo * (1f - face))) / alpha, alpha);
            }
        }
    }

    private static Layer DrawGlyphs(PlaceTitleFont font, IReadOnlyList<PlaceTitleFont.PlacedGlyph> glyphs, Layer target, float left, float scale, LineStyle style)
    {
        int top = (int)MathF.Round(style.Baseline - font.Baseline * scale);
        float softness = MathF.Min(0.62f / MathF.Max(1f, scale), style.Threshold - 0.06f);
        var masks = new Dictionary<int, Layer>();
        foreach (var glyph in glyphs)
        {
            if (!masks.TryGetValue(glyph.Code, out var mask))
            {
                var (values, width, height) = font.MaskOf(glyph.Code);
                mask = Blur(Enlarge(new Layer(values, width, height), scale), 0.36f * scale);
                for (int i = 0; i < mask.Values.Length; i++) mask.Values[i] = SmoothStep(style.Threshold - softness, style.Threshold + softness, mask.Values[i]);
                masks[glyph.Code] = mask;
            }

            int offset = (int)MathF.Round(left + (glyph.X - PlaceTitleFont.GlyphMargin) * scale);
            for (int y = Math.Max(0, -top); y < Math.Min(mask.Rows, target.Rows - top); y++)
            {
                for (int x = Math.Max(0, -offset); x < Math.Min(mask.Columns, target.Columns - offset); x++)
                {
                    int at = (y + top) * target.Columns + x + offset;
                    target.Values[at] = MathF.Max(target.Values[at], mask.Values[y * mask.Columns + x]);
                }
            }
        }
        return target;
    }

    private static float[] DrawUnderline(Layer letters, LineStyle style)
    {
        int first = letters.Columns;
        int last = -1;
        for (int i = 0; i < letters.Values.Length; i++)
        {
            if (letters.Values[i] <= 0.5f) continue;
            first = Math.Min(first, i % letters.Columns);
            last = Math.Max(last, i % letters.Columns);
        }

        float[] line = new float[letters.Values.Length];
        int top = (int)(style.Baseline + style.CapHeight * 0.30f);
        int thickness = Math.Max(2, (int)MathF.Round(style.CapHeight * 0.075f));
        for (int y = top; y < top + thickness; y++)
            for (int x = first; x <= last; x++) line[y * letters.Columns + x] = 1f;
        return line;
    }

    private static Vector3 Engrave(float height, float relief)
    {
        float position = Math.Clamp(height, 0f, 1f);
        var color = GoldAt(position) * FaceTint;
        if (relief > 0f)
        {
            var light = new Vector3(1f, 0.985f - 0.06f * position, 0.90f - 0.34f * position);
            return Vector3.Lerp(color, light, MathF.Min(0.97f, MathF.Pow(relief, 1.15f) * 1.5f));
        }
        return Vector3.Max(Vector3.Zero, color * (Vector3.One - ShadeStrength * MathF.Min(0.78f, -relief * 1.05f)));
    }

    private static Vector3 GoldAt(float position)
    {
        for (int i = 1; i < Gold.Length; i++)
        {
            if (position > Gold[i].At) continue;
            var (from, to) = (Gold[i - 1], Gold[i]);
            return Vector3.Lerp(from.Color, to.Color, (position - from.At) / (to.At - from.At));
        }
        return Gold[^1].Color;
    }

    private static float Slope(Layer layer, int at)
        => (layer.Values[at + 1] - layer.Values[at - 1]) * 0.50f + (layer.Values[at + layer.Columns] - layer.Values[at - layer.Columns]) * 0.86f;

    private static void Blend(byte[] image, int x, int y, Vector3 color, float alpha)
    {
        int at = (y * Width + x) * Channels;
        float under = image[at + 3] / 255f * (1f - alpha);
        float total = alpha + under;
        var below = new Vector3(image[at], image[at + 1], image[at + 2]) / 255f;
        var mixed = (color * alpha + below * under) / total;
        image[at] = ToByte(mixed.X);
        image[at + 1] = ToByte(mixed.Y);
        image[at + 2] = ToByte(mixed.Z);
        image[at + 3] = ToByte(total);
    }

    private static byte ToByte(float value) => (byte)Math.Clamp(value * 255f + 0.5f, 0f, 255f);

    private static float[] Merge(float[] first, float[] second)
    {
        float[] merged = new float[first.Length];
        for (int i = 0; i < merged.Length; i++) merged[i] = MathF.Max(first[i], second[i]);
        return merged;
    }

    private static float SmoothStep(float from, float to, float value)
    {
        float t = Math.Clamp((value - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static Layer Enlarge(Layer source, float scale)
    {
        int width = (int)MathF.Ceiling(source.Columns * scale);
        int height = (int)MathF.Ceiling(source.Rows * scale);
        float[] wide = new float[width * source.Rows];
        Span<float> weights = stackalloc float[LanczosRadius * 2];
        for (int x = 0; x < width; x++)
        {
            int first = Weigh(x, scale, weights);
            for (int y = 0; y < source.Rows; y++)
            {
                float sum = 0f;
                for (int k = 0; k < weights.Length; k++)
                    if (first + k >= 0 && first + k < source.Columns) sum += weights[k] * source.Values[y * source.Columns + first + k];
                wide[y * width + x] = sum;
            }
        }

        float[] enlarged = new float[width * height];
        for (int y = 0; y < height; y++)
        {
            int first = Weigh(y, scale, weights);
            for (int k = 0; k < weights.Length; k++)
            {
                if (first + k < 0 || first + k >= source.Rows) continue;
                for (int x = 0; x < width; x++) enlarged[y * width + x] += weights[k] * wide[(first + k) * width + x];
            }
        }
        return new Layer(enlarged, width, height);
    }

    private static int Weigh(int position, float scale, Span<float> weights)
    {
        float center = (position + 0.5f) / scale - 0.5f;
        int first = (int)MathF.Floor(center) - LanczosRadius + 1;
        float total = 0f;
        for (int k = 0; k < weights.Length; k++)
        {
            weights[k] = Lanczos(center - (first + k));
            total += weights[k];
        }
        for (int k = 0; k < weights.Length; k++) weights[k] /= total;
        return first;
    }

    private static float Lanczos(float x)
    {
        x = MathF.Abs(x);
        if (x < 1e-5f) return 1f;
        if (x >= LanczosRadius) return 0f;
        float angle = MathF.PI * x;
        return LanczosRadius * MathF.Sin(angle) * MathF.Sin(angle / LanczosRadius) / (angle * angle);
    }

    private static Layer Blur(Layer source, float sigma)
    {
        int radius = (int)MathF.Ceiling(sigma * 3f);
        float[] kernel = new float[2 * radius + 1];
        for (int i = -radius; i <= radius; i++) kernel[i + radius] = MathF.Exp(-i * i / (2f * sigma * sigma));
        float total = kernel.Sum();
        for (int i = 0; i < kernel.Length; i++) kernel[i] /= total;

        float[] across = new float[source.Values.Length];
        float[] blurred = new float[source.Values.Length];
        for (int y = 0; y < source.Rows; y++)
        {
            int row = y * source.Columns;
            for (int x = 0; x < source.Columns; x++)
            {
                float sum = 0f;
                for (int i = Math.Max(-radius, -x); i <= Math.Min(radius, source.Columns - 1 - x); i++) sum += source.Values[row + x + i] * kernel[i + radius];
                across[row + x] = sum;
            }
        }
        for (int y = 0; y < source.Rows; y++)
        {
            for (int i = Math.Max(-radius, -y); i <= Math.Min(radius, source.Rows - 1 - y); i++)
            {
                float weight = kernel[i + radius];
                var from = across.AsSpan((y + i) * source.Columns, source.Columns);
                var to = blurred.AsSpan(y * source.Columns, source.Columns);
                for (int x = 0; x < to.Length; x++) to[x] += from[x] * weight;
            }
        }
        return source with { Values = blurred };
    }
}

public static class PlaceTitleLayout
{
    private const float BlockWidth = 1024f;
    private const float BlockCenter = 95f;
    private const float WidestRatio = 16f / 9f;
    private const float CoverWidth = 0.5f;

    public static (Vector2 Min, Vector2 Max) Of(Vector2 screenPosition, Vector2 screenSize, float zoom)
    {
        float scale = MathF.Min(screenSize.X, screenSize.Y * WidestRatio) / BlockWidth * zoom;
        float height = BlockWidth * PlaceTitleImage.Height / PlaceTitleImage.Width;
        var center = screenPosition + screenSize / 2f;
        return (center - new Vector2(BlockWidth / 2f, BlockCenter) * scale, center + new Vector2(BlockWidth / 2f, height - BlockCenter) * scale);
    }

    public static bool IsCoveredBy(Vector2 windowPosition, Vector2 windowSize, Vector2 screenPosition, Vector2 screenSize)
    {
        var (min, max) = Of(screenPosition, screenSize, 1f);
        float margin = (max.X - min.X) * (1f - CoverWidth) / 2f;
        return windowPosition.X < max.X - margin && windowPosition.X + windowSize.X > min.X + margin
            && windowPosition.Y < max.Y && windowPosition.Y + windowSize.Y > min.Y;
    }
}

public sealed class PlaceTitleFont
{
    public const int GlyphMargin = 3;
    private const int GlyphTableHeaderSize = 0x20;
    private const int KerningTableHeaderSize = 0x10;
    private const int EntrySize = 16;
    private const byte Opaque = 128;
    private static readonly int[] ChannelBytes = [2, 1, 0, 3];

    private readonly Dictionary<int, Glyph> _glyphs = [];
    private readonly Dictionary<(int Left, int Right), int> _kerning = [];
    private readonly Dictionary<int, byte[]> _textures = [];
    private readonly Func<int, byte[]> _readTexture;
    private readonly Lazy<(int Top, int Baseline)> _capital;
    private readonly int _textureWidth;
    private readonly float _wordGap;

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Glyph(int Texture, int X, int Y, int Width, int Height, int Advance, int OffsetY);

    [StructLayout(LayoutKind.Auto)]
    public readonly record struct PlacedGlyph(int Code, float X);

    public PlaceTitleFont(byte[] definition, Func<int, byte[]> readTexture, string misdrawn, float wordGap)
    {
        _readTexture = readTexture;
        _capital = new Lazy<(int Top, int Baseline)>(MeasureCapital);
        _wordGap = wordGap;
        var rejected = misdrawn.EnumerateRunes().ToHashSet();
        int glyphTable = ReadInt(definition, 8);
        int kerningTable = ReadInt(definition, 12);
        _textureWidth = ReadShort(definition, glyphTable + 16);
        LineHeight = ReadInt(definition, glyphTable + 24);

        int glyphCount = ReadInt(definition, glyphTable + 4);
        for (int i = 0; i < glyphCount; i++)
        {
            int entry = glyphTable + GlyphTableHeaderSize + i * EntrySize;
            if (ToRune(ReadInt(definition, entry)) is not { } rune || rejected.Contains(rune) || PlaceTitleText.IsMark(rune)) continue;
            int width = definition[entry + 12];
            _glyphs[rune.Value] = new Glyph(ReadShort(definition, entry + 6), ReadShort(definition, entry + 8), ReadShort(definition, entry + 10),
                width, definition[entry + 13], width + (sbyte)definition[entry + 14], (sbyte)definition[entry + 15]);
        }

        int kerningCount = Math.Min(ReadInt(definition, glyphTable + 8), ReadInt(definition, kerningTable + 4));
        for (int i = 0; i < kerningCount; i++)
        {
            int entry = kerningTable + KerningTableHeaderSize + i * EntrySize;
            if (ToRune(ReadInt(definition, entry)) is { } left && ToRune(ReadInt(definition, entry + 4)) is { } right)
                _kerning[(left.Value, right.Value)] = ReadInt(definition, entry + 12);
        }
    }

    public int LineHeight { get; }
    public int CapTop => _capital.Value.Top;
    public int Baseline => _capital.Value.Baseline;
    public int CapHeight => Baseline - CapTop;

    public string? Adapt(string text)
    {
        var adapted = new StringBuilder(text.Length);
        bool isReadable = false;
        foreach (var rune in text.EnumerateRunes())
        {
            bool isWord = Rune.IsLetter(rune) || Rune.IsNumber(rune);
            if (Substitute(rune) is { } shown)
            {
                adapted.Append(shown);
                isReadable |= isWord;
            }
            else if (isWord) return null;
            else if (!PlaceTitleText.IsMark(rune)) adapted.Append(' ');
        }
        return isReadable ? PlaceTitleText.Clean(adapted.ToString()) : null;
    }

    public IReadOnlyList<PlacedGlyph> Arrange(string text, float letterSpacing, float wordSpacing, out float width)
    {
        var placed = new List<PlacedGlyph>(text.Length);
        int? previous = null;
        float x = 0f;
        width = 0f;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!_glyphs.TryGetValue(rune.Value, out var glyph)) continue;
            if (previous is { } left) x += _kerning.GetValueOrDefault((left, rune.Value)) + letterSpacing;
            previous = rune.Value;
            if (rune.Value == ' ')
            {
                x += glyph.Advance + _wordGap + wordSpacing;
                continue;
            }
            placed.Add(new PlacedGlyph(rune.Value, x));
            width = x + glyph.Width;
            x += glyph.Advance;
        }
        return placed;
    }

    public (float[] Mask, int Width, int Height) MaskOf(int code)
    {
        var glyph = _glyphs[code];
        byte[] pixels = PixelsOf(glyph);
        int width = glyph.Width + GlyphMargin * 2;
        float[] mask = new float[width * LineHeight];
        for (int y = 0; y < glyph.Height; y++)
        {
            int row = y + glyph.OffsetY;
            if (row < 0 || row >= LineHeight) continue;
            for (int x = 0; x < glyph.Width; x++)
                mask[row * width + x + GlyphMargin] = AlphaAt(pixels, glyph, x, y) / 255f;
        }
        return (mask, width, LineHeight);
    }

    private string? Substitute(Rune rune)
    {
        if (_glyphs.ContainsKey(rune.Value)) return rune.ToString();

        string replacement = rune.Value switch
        {
            0x2026 => "...",
            0x2022 or 0x2027 or 0x2219 or 0x30FB => "·",
            0x2010 or 0x2011 or 0x2012 or 0x2015 or 0x2212 => "-",
            _ => string.Concat(PlaceTitleText.Normalize(rune.ToString(), NormalizationForm.FormKD).EnumerateRunes().Where(r => !PlaceTitleText.IsMark(r))),
        };
        return replacement.Length > 0 && replacement.EnumerateRunes().All(r => _glyphs.ContainsKey(r.Value)) ? replacement : null;
    }

    private (int Top, int Baseline) MeasureCapital()
    {
        var glyph = _glyphs['H'];
        byte[] pixels = PixelsOf(glyph);
        int top = int.MaxValue;
        int bottom = 0;
        for (int y = 0; y < glyph.Height; y++)
        {
            for (int x = 0; x < glyph.Width; x++)
            {
                if (AlphaAt(pixels, glyph, x, y) < Opaque) continue;
                top = Math.Min(top, y + glyph.OffsetY);
                bottom = Math.Max(bottom, y + glyph.OffsetY + 1);
            }
        }
        return bottom > top ? (top, bottom) : throw new InvalidDataException("Police du jeu illisible : capitale vide");
    }

    private byte[] PixelsOf(Glyph glyph)
    {
        int index = glyph.Texture / ChannelBytes.Length;
        if (!_textures.TryGetValue(index, out byte[]? pixels)) _textures[index] = pixels = _readTexture(index);
        return pixels;
    }

    private byte AlphaAt(byte[] pixels, Glyph glyph, int x, int y)
        => pixels[((glyph.Y + y) * _textureWidth + glyph.X + x) * ChannelBytes.Length + ChannelBytes[glyph.Texture % ChannelBytes.Length]];

    private static Rune? ToRune(int packed)
    {
        Span<byte> utf8 = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(utf8, packed);
        int start = 0;
        while (start < sizeof(int) - 1 && utf8[start] == 0) start++;
        return Rune.DecodeFromUtf8(utf8[start..], out var rune, out _) == OperationStatus.Done ? rune : null;
    }

    private static int ReadInt(byte[] source, int offset) => BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(offset, sizeof(int)));

    private static int ReadShort(byte[] source, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(offset, sizeof(ushort)));
}
