using UmbraSync.API.Data;
using UmbraSync.API.Data.Enum;
using UmbraSync.Services.CharaData;
using UmbraSync.Utils;

namespace UmbraSync.Modules.Housing.Services;

public sealed record NpcTexture(string Hash, IReadOnlyCollection<string> GamePaths, bool NormalMap, bool Reduced);

public static class NpcTextureRules
{
    public static IEnumerable<FileReplacementData> Files(IEnumerable<HousingNpcEntry> entries, bool playerOnly)
        => entries
            .SelectMany(entry => entry.LiveData?.FileReplacements ?? [])
            .Where(kind => !playerOnly || kind.Key == ObjectKind.Player)
            .SelectMany(kind => kind.Value)
            .Where(file => string.IsNullOrEmpty(file.FileSwapPath) && !string.IsNullOrEmpty(file.Hash));

    public static List<FileReplacementData> Files(IEnumerable<StageShareModRef> mods, IReadOnlySet<string>? untouched = null)
        => [.. mods.Where(mod => mod.IsFile && untouched?.Contains(mod.Hash) != true).Select(mod => new FileReplacementData { Hash = mod.Hash, GamePaths = [mod.GamePath] })];

    public static List<NpcTexture> Select(IEnumerable<FileReplacementData> files, Func<string, bool> isFinal, Func<string, bool> isReduced)
    {
        var textures = new List<NpcTexture>();
        foreach (var group in files.GroupBy(file => file.Hash, StringComparer.OrdinalIgnoreCase))
        {
            if (!FileHash.IsAccepted(group.Key) || isFinal(group.Key)) continue;

            var paths = group.SelectMany(file => file.GamePaths).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool texture = paths.Count > 0 && paths.All(path => path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase));
            if (!texture || UfcTexture.IsIndexMap(paths)) continue;

            textures.Add(new NpcTexture(group.Key, paths, UfcTexture.IsNormalMap(paths), isReduced(group.Key)));
        }
        return textures;
    }

    public static bool CouldLighten(NpcTexture texture, ReadOnlySpan<byte> header)
        => texture.Reduced
            ? !texture.NormalMap && UfcTexture.CouldConvertToBc7(header)
            : UfcTexture.CouldLighten(header, texture.NormalMap);

    public static bool TryReuse(NpcTexture texture, NpcLightTextureMemory memory, Func<string, FileHashes?> resolve,
        Func<string, bool> isLocal, out FileHashes? light)
    {
        light = null;
        if (!memory.TryGet(texture.Hash, texture.NormalMap, out string? hash)) return false;
        if (hash == null) return true;

        light = resolve(hash);
        if (light == null && !isLocal(texture.Hash)) light = new FileHashes(hash, string.Empty);
        return light != null;
    }

    public static void Replace(IEnumerable<HousingNpcEntry> copies, bool playerOnly, IReadOnlyDictionary<string, FileHashes> light)
    {
        foreach (var file in Files(copies, playerOnly))
        {
            if (!light.TryGetValue(file.Hash, out var replacement)) continue;
            file.Hash = replacement.Sha1;
            file.Blake3 = replacement.Blake3;
        }
    }

    public static void Replace(IEnumerable<StageShareModRef> mods, IReadOnlySet<string> untouched, IReadOnlyDictionary<string, FileHashes> light, Func<string, long?> sizeOf)
    {
        foreach (var mod in mods.Where(mod => mod.IsFile && !untouched.Contains(mod.Hash)))
        {
            if (!light.TryGetValue(mod.Hash, out var replacement) || sizeOf(replacement.Sha1) is not { } size) continue;
            mod.Hash = replacement.Sha1;
            mod.Size = size;
        }
    }

    public static List<string>? Marks(IEnumerable<FileReplacementData> files, Func<string, bool> isLight)
    {
        var marks = files.Select(file => file.Hash).Where(isLight).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return marks.Count == 0 ? null : marks;
    }
}
