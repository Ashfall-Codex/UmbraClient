using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace UmbraSync.Modules.Housing.Services;

public static class StageDefinitionRewriter
{
    public const string HashMarkerPrefix = "umbra://";
    private const string ModpacksProperty = "EmbeddedModpacks";
    private const string ResourcesProperty = "ModdedResources";
    private const string TypeProperty = "$type";
    private const string LegacyTypeProperty = "Type";
    private const string DiskPathProperty = "SourceDiskPath";
    private const string DiskType = "Disk";
    private const string EmbeddedType = "Embedded";
    private const string GameType = "Game";
    private const string GameSourceProperty = "SourceGamePath";
    private const string GamePathSuffix = "GamePath";
    private const string EmbeddedDataProperty = "CompressedDataBytes";
    private const string CompressionProperty = "CompressionScheme";
    private const string NoCompression = "None";
    private const string ZlibCompression = "Zlib";
    private const string InfoProperty = "Info";
    private const string NameProperty = "Name";
    private const string ModDirectoryProperty = "PenumbraSourceModDirectory";
    private const int Sha1HashLength = 40;
    private static readonly JsonSerializerOptions CompactBase64 = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public readonly record struct ModResource(string ModpackId, string GamePath, JsonObject Node, string Type);

    public readonly record struct ResolveResult(int Resolved, int Oversized, IReadOnlyList<string> Unresolved);

    public static IReadOnlyList<ModResource> EnumerateResources(JsonNode root)
    {
        var result = new List<ModResource>();
        if (root is not JsonObject rootObject || rootObject[ModpacksProperty] is not JsonObject modpacks)
            return result;

        foreach (var (modpackId, modpackNode) in modpacks)
        {
            if (modpackNode is not JsonObject modpack || modpack[ResourcesProperty] is not JsonObject resources)
                continue;
            foreach (var (gamePath, resourceNode) in resources)
            {
                if (resourceNode is not JsonObject resource) continue;
                result.Add(new ModResource(modpackId, gamePath, resource, ReadType(resource)));
            }
        }
        return result;
    }

    private static string ReadType(JsonObject resourceNode)
    {
        if (TryReadString(resourceNode[TypeProperty], out string? type)) return type;
        return TryReadString(resourceNode[LegacyTypeProperty], out string? legacyType) ? legacyType : string.Empty;
    }

    public static bool IsGameSwap(ModResource resource) => string.Equals(resource.Type, GameType, StringComparison.Ordinal);

    public static string? ReadGameSource(JsonObject resourceNode)
        => TryReadString(resourceNode[GameSourceProperty], out string? path) ? path.Replace('\\', '/') : null;

    public static string Serialize(JsonNode root) => root.ToJsonString(CompactBase64);

    public static void ReplaceWithMarker(JsonObject resourceNode, string hash)
    {
        resourceNode.Clear();
        resourceNode[TypeProperty] = DiskType;
        resourceNode[DiskPathProperty] = HashMarkerPrefix + hash;
    }

    public static bool RemoveResource(ModResource resource)
    {
        if (resource.Node.Parent is not JsonObject resources) return false;
        return resources.Remove(resource.GamePath);
    }

    public static string? ReadMarker(JsonObject resourceNode)
    {
        if (!string.Equals(ReadType(resourceNode), DiskType, StringComparison.Ordinal)) return null;
        string? path = resourceNode[DiskPathProperty]?.GetValue<string>();
        if (path == null || !path.StartsWith(HashMarkerPrefix, StringComparison.Ordinal)) return null;
        string hash = path[HashMarkerPrefix.Length..];
        return hash.Length == 0 ? null : hash;
    }

    public static IReadOnlyList<string> CollectMarkers(JsonNode root)
    {
        var hashes = new List<string>();
        foreach (var resource in EnumerateResources(root))
        {
            string? hash = ReadMarker(resource.Node);
            if (hash != null && !hashes.Contains(hash, StringComparer.Ordinal))
                hashes.Add(hash);
        }
        return hashes;
    }

    public static int RestoreResources(JsonNode root, IEnumerable<StageShareModRef> mods)
    {
        if (root is not JsonObject rootObject || rootObject[ModpacksProperty] is not JsonObject modpacks) return 0;

        int restored = 0;
        foreach (var mod in mods)
        {
            if (modpacks[mod.ModpackId] is not JsonObject modpack) continue;
            if (modpack[ResourcesProperty] is not JsonObject resources)
            {
                resources = [];
                modpack[ResourcesProperty] = resources;
            }
            if (resources.ContainsKey(mod.GamePath)) continue;

            var resource = new JsonObject();
            if (mod.IsFile)
            {
                ReplaceWithMarker(resource, mod.Hash);
            }
            else
            {
                resource[TypeProperty] = GameType;
                resource[GameSourceProperty] = mod.SourceGamePath;
            }
            resources[mod.GamePath] = resource;
            restored++;
        }
        return restored;
    }

    public static int ReuseEmbedded(JsonNode root, JsonNode source, IReadOnlyDictionary<(string Pack, string Path), string> knownHashes)
    {
        var available = EnumerateResources(source).Where(r => string.Equals(r.Type, EmbeddedType, StringComparison.Ordinal)).ToDictionary(r => (r.ModpackId, r.GamePath), r => r);
        int reused = 0;
        foreach (var resource in EnumerateResources(root))
        {
            var key = (resource.ModpackId, resource.GamePath);
            if (ReadMarker(resource.Node) is not { } hash || !available.TryGetValue(key, out var local)
                || !string.Equals(knownHashes.GetValueOrDefault(key), hash, StringComparison.OrdinalIgnoreCase)
                || resource.Node.Parent is not JsonObject resources || !RemoveResource(local)) continue;
            resources[resource.GamePath] = local.Node;
            reused++;
        }
        return reused;
    }

    public static ResolveResult ResolveMarkers(JsonNode root, Func<string, string?> resolvePath, long maxBytes, CancellationToken ct = default, bool forEditing = false)
    {
        var unresolved = new List<string>();
        var found = new List<(ModResource Resource, string Hash, string Path)>();
        long total = 0;
        foreach (var resource in EnumerateResources(root))
        {
            string? hash = ReadMarker(resource.Node);
            if (hash == null) continue;
            string? path = resolvePath(hash);
            var file = string.IsNullOrEmpty(path) ? null : new FileInfo(path);
            if (file is not { Exists: true })
            {
                unresolved.Add(hash);
                RemoveResource(resource);
                continue;
            }
            total += file.Length;
            found.Add((resource, hash, file.FullName));
        }

        if (total > maxBytes)
        {
            foreach (var (resource, _, _) in found) RemoveResource(resource);
            return new ResolveResult(0, found.Count, unresolved);
        }

        int resolved = 0;
        foreach (var (resource, hash, path) in found)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                byte[] data = File.ReadAllBytes(path);
                if (forEditing && !HasHash(data, hash))
                {
                    unresolved.Add(hash);
                    RemoveResource(resource);
                    continue;
                }
                ReplaceWithEmbedded(resource.Node, data, forEditing);
                resolved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unresolved.Add(hash);
                RemoveResource(resource);
            }
        }
        return new ResolveResult(resolved, 0, unresolved);
    }

    private static bool HasHash(byte[] data, string hash)
        => hash.Length != Sha1HashLength || string.Equals(Convert.ToHexString(SHA1.HashData(data)), hash, StringComparison.OrdinalIgnoreCase);

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(data);
        return output.ToArray();
    }

    public static bool IsSelfContained(JsonNode root)
        => EnumerateResources(root).All(r => r.Type is EmbeddedType or GameType);

    public static void DropUnsafeModDirectories(JsonNode root)
    {
        if ((root as JsonObject)?[ModpacksProperty] is not JsonObject modpacks) return;
        foreach (var modpack in modpacks.Select(m => m.Value).OfType<JsonObject>())
        {
            if (TryReadString(modpack[ModDirectoryProperty], out string? directory)
                && (directory.Contains("..", StringComparison.Ordinal) || directory.AsSpan().ContainsAny('/', '\\', ':')))
                modpack[ModDirectoryProperty] = string.Empty;
        }
    }

    public static void WriteStageName(JsonNode root, string name)
    {
        if ((root as JsonObject)?[InfoProperty] is JsonObject info) info[NameProperty] = name;
    }

    private static void ReplaceWithEmbedded(JsonObject resourceNode, byte[] data, bool isCompressed)
    {
        resourceNode.Clear();
        resourceNode[TypeProperty] = EmbeddedType;
        resourceNode[EmbeddedDataProperty] = Convert.ToBase64String(isCompressed ? Compress(data) : data);
        resourceNode[CompressionProperty] = isCompressed ? ZlibCompression : NoCompression;
    }

    public static bool IsReceivedDefinitionSafe(JsonNode? node, Func<string, bool> isUnrootedPath, Func<string, bool> isFileHash)
    {
        if (node is JsonArray array)
        {
            foreach (JsonNode? item in array)
            {
                if (!IsReceivedDefinitionSafe(item, isUnrootedPath, isFileHash))
                    return false;
            }
            return true;
        }

        if (node is not JsonObject obj)
            return true;

        foreach (var (name, child) in obj)
        {
            if (string.Equals(name, EmbeddedDataProperty, StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.Equals(name, DiskPathProperty, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadString(child, out string? diskPath)
                    || !diskPath.StartsWith(HashMarkerPrefix, StringComparison.Ordinal)
                    || !isFileHash(diskPath[HashMarkerPrefix.Length..]))
                    return false;
                continue;
            }

            if (child is JsonValue && name.EndsWith(GamePathSuffix, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadString(child, out string? gamePath) || (gamePath.Length > 0 && !isUnrootedPath(gamePath)))
                    return false;
                continue;
            }

            if (!IsReceivedDefinitionSafe(child, isUnrootedPath, isFileHash))
                return false;
        }

        return true;
    }

    private static bool TryReadString(JsonNode? node, [NotNullWhen(true)] out string? text)
    {
        text = null;
        return node is JsonValue value && value.TryGetValue(out text) && text != null;
    }

    public static string ReadStageName(JsonNode root)
        => (root as JsonObject)?[InfoProperty]?[NameProperty]?.GetValue<string>() ?? string.Empty;

    public static int ReadFormatVersion(JsonNode root)
    {
        JsonNode? node = (root as JsonObject)?["FormatVersion"];
        return node != null && node.GetValueKind() == System.Text.Json.JsonValueKind.Number ? node.GetValue<int>() : 0;
    }
}
