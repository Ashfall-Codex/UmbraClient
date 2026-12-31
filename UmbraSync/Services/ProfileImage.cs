using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace UmbraSync.Services;

public sealed class ProfileImage
{
    private const int MaxEncodedBytes = 16 * 1024 * 1024;
    private const int MaxDimension = 4096;

    private static readonly DecoderOptions AcceptedFormats = new()
    {
        Configuration = new Configuration(new PngConfigurationModule(), new JpegConfigurationModule()),
    };

    private static readonly ConditionalWeakTable<string, ProfileImage> DecodedImages = [];

    public static readonly ProfileImage Empty = new(null, null, null);

    private readonly Lazy<byte[]>? _decoded;
    private readonly ProfileImageStore? _store;

    private ProfileImage(Lazy<byte[]>? decoded, ProfileImageStore? store, string? storedHash)
    {
        _decoded = decoded;
        _store = store;
        StoredHash = storedHash;
    }

    internal string? StoredHash { get; }

    internal object TextureKey => (object?)StoredHash ?? this;

    public bool HasImage => _decoded != null || StoredHash != null;

    internal bool IsAwaitingStorage => _decoded != null;

    public byte[] ReadNow() => _store != null
        ? _store.ReadNow(StoredHash!)
        : _decoded?.Value ?? Array.Empty<byte>();

    public static ProfileImage FromBase64(string? base64) => string.IsNullOrEmpty(base64)
        ? Empty
        : DecodedImages.GetValue(base64, static value => new ProfileImage(new Lazy<byte[]>(() => Decode(value)), null, null));

    internal static ProfileImage FromStore(ProfileImageStore store, string hash) => new(null, store, hash);

    internal ProfileImage StoreIn(ProfileImageStore store)
    {
        if (StoredHash != null || !HasImage) return this;

        var bytes = ReadNow();
        if (bytes.Length == 0) return Empty;

        var hash = store.Put(bytes);
        return hash == null ? this : FromStore(store, hash);
    }

    internal static byte[] Decode(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return Array.Empty<byte>();

        try
        {
            var bytes = Convert.FromBase64String(base64);
            return IsAcceptable(bytes) ? bytes : Array.Empty<byte>();
        }
        catch (FormatException)
        {
            return Array.Empty<byte>();
        }
    }

    // Teinte la plus présente d'un logo, ramenée à une clarté constante ; null s'il est en noir, blanc ou gris.
    internal static Vector4? FindMainColor(byte[] bytes)
    {
        const int sampleSize = 32;
        const int hueSteps = 12;
        const float minColorfulness = 0.04f;
        if (!IsAcceptable(bytes)) return null;

        try
        {
            var options = new DecoderOptions
            {
                Configuration = AcceptedFormats.Configuration,
                MaxFrames = 1,
                SkipMetadata = true,
                TargetSize = new Size(sampleSize, sampleSize),
            };
            using var image = Image.Load<Rgba32>(options, bytes);
            var sums = new Vector3[hueSteps];
            var weights = new float[hueSteps];
            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    var pixel = image[x, y].ToVector4();
                    float high = MathF.Max(pixel.X, MathF.Max(pixel.Y, pixel.Z));
                    float chroma = high - MathF.Min(pixel.X, MathF.Min(pixel.Y, pixel.Z));
                    float weight = chroma * pixel.W;
                    if (weight <= 0.02f) continue;
                    float hue;
                    if (high <= pixel.X) hue = (pixel.Y - pixel.Z) / chroma;
                    else if (high <= pixel.Y) hue = 2f + (pixel.Z - pixel.X) / chroma;
                    else hue = 4f + (pixel.X - pixel.Y) / chroma;
                    int step = (int)MathF.Round((hue + 6f) % 6f * hueSteps / 6f) % hueSteps;
                    sums[step] += new Vector3(pixel.X, pixel.Y, pixel.Z) * weight;
                    weights[step] += weight;
                }
            }

            if (weights.Sum() / (image.Width * image.Height) < minColorfulness) return null;
            int main = Array.IndexOf(weights, weights.Max());
            var color = sums[main] / weights[main];
            float brightest = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
            color = Vector3.Lerp(color / brightest, Vector3.One, 0.25f) * 0.95f;
            return new Vector4(color, 1f);
        }
        catch (Exception ex) when (ex is ImageFormatException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsAcceptable(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaxEncodedBytes) return false;

        try
        {
            var info = Image.Identify(AcceptedFormats, bytes);
            return info.Width is > 0 and <= MaxDimension && info.Height is > 0 and <= MaxDimension;
        }
        catch (Exception ex) when (ex is ImageFormatException or NotSupportedException)
        {
            return false;
        }
    }
}
