using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UmbraSync.Modules.Housing.Services;

public sealed record StageMergeResult(StageSharePlaintextV1 Content, IReadOnlyList<string> Overlaps, bool AddsNothing, bool MatchesMine);

public static class StageMerge
{
    private const string ObjectsProperty = "Objects";
    private const string ModpacksProperty = "EmbeddedModpacks";
    private const string InfoProperty = "Info";
    private const string FormatProperty = "FormatVersion";
    private const string ModpackIdProperty = "ModpackId";
    private const string NameProperty = "DisplayName";

    private readonly record struct Version(JsonObject? Raw, JsonObject? Normal)
    {
        public Version In(string property) => new(Raw?[property] as JsonObject, Normal?[property] as JsonObject);
    }

    public static StageMergeResult? Merge(StageSharePlaintextV1 known, StageSharePlaintextV1 mine, StageSharePlaintextV1 online, Func<string, string?> normalize)
    {
        if (Read(known, normalize) is not { } baseVersion || Read(mine, normalize) is not { } mineVersion || Read(online, normalize) is not { } onlineVersion) return null;

        List<string> overlaps = [];
        var root = MergeEntries(baseVersion, mineVersion, onlineVersion, [], isObjectMap: false, name => name is ObjectsProperty or ModpacksProperty or InfoProperty or FormatProperty);
        root[FormatProperty] = Math.Max(StageDefinitionRewriter.ReadFormatVersion(mineVersion.Raw!), StageDefinitionRewriter.ReadFormatVersion(onlineVersion.Raw!));
        root[InfoProperty] = MergeEntries(baseVersion.In(InfoProperty), mineVersion.In(InfoProperty), onlineVersion.In(InfoProperty), [], isObjectMap: false);
        var objects = MergeEntries(baseVersion.In(ObjectsProperty), mineVersion.In(ObjectsProperty), onlineVersion.In(ObjectsProperty), overlaps, isObjectMap: true);
        root[ObjectsProperty] = objects;
        var modpacks = MergeEntries(baseVersion.In(ModpacksProperty), mineVersion.In(ModpacksProperty), onlineVersion.In(ModpacksProperty), overlaps, isObjectMap: false);
        root[ModpacksProperty] = modpacks;

        var files = MergeFiles(known.ModFiles, mine.ModFiles, online.ModFiles);
        RestoreUsedModpacks(objects, modpacks, files, [(onlineVersion, online), (mineVersion, mine), (baseVersion, known)]);

        string stageName = StageDefinitionRewriter.ReadStageName(root);
        var content = new StageSharePlaintextV1
        {
            StageName = string.IsNullOrWhiteSpace(stageName) ? online.StageName : stageName,
            StageFormatVersion = StageDefinitionRewriter.ReadFormatVersion(root),
            DefinitionJson = root.ToJsonString(),
            Translation = online.Translation,
            Rotation = online.Rotation,
            UniformScale = online.UniformScale,
            Files = online.Files,
            NpcBlock = online.NpcBlock,
            ModFiles = [.. files.Values.Where(f => modpacks.ContainsKey(f.ModpackId))],
        };
        if (Read(content, normalize) is not { } merged) return null;
        return new StageMergeResult(content, [.. overlaps.Distinct(StringComparer.Ordinal)],
            IsSame(merged, content, onlineVersion, online), IsSame(merged, content, mineVersion, mine));
    }

    public static IReadOnlyDictionary<string, string>? ChangedObjects(StageSharePlaintextV1 before, StageSharePlaintextV1 after, Func<string, string?> normalize)
    {
        if (Read(before, normalize) is not { } old || Read(after, normalize) is not { } current) return null;
        Dictionary<string, string> changed = new(StringComparer.Ordinal);
        CollectChanges(old.Normal![ObjectsProperty] as JsonObject, current.Normal![ObjectsProperty] as JsonObject, changed);
        return changed;
    }

    private static void CollectChanges(JsonObject? before, JsonObject? after, Dictionary<string, string> changed)
    {
        foreach (string key in KeysOf(before, after))
        {
            var (old, current) = (before?[key] as JsonObject, after?[key] as JsonObject);
            if (JsonNode.DeepEquals(old, current)) continue;
            if (old?[ObjectsProperty] is JsonObject oldChildren && current?[ObjectsProperty] is JsonObject children)
            {
                CollectChanges(oldChildren, children, changed);
                if (JsonNode.DeepEquals(WithoutChildren(old), WithoutChildren(current))) continue;
            }
            changed[key] = NameOf(current ?? old);
        }
    }

    private static Version? Read(StageSharePlaintextV1 content, Func<string, string?> normalize)
    {
        try
        {
            return JsonNode.Parse(content.DefinitionJson) is JsonObject raw && normalize(content.DefinitionJson) is { } text && JsonNode.Parse(text) is JsonObject normal
                ? new Version(raw, normal)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject MergeEntries(Version known, Version mine, Version online, List<string> overlaps, bool isObjectMap, Func<string, bool>? skips = null)
    {
        JsonObject merged = [];
        foreach (string key in KeysOf(online.Raw, mine.Raw, known.Raw))
        {
            if (skips?.Invoke(key) == true) continue;
            var (k, m, o) = (known.Normal?[key], mine.Normal?[key], online.Normal?[key]);
            bool isInMine = mine.Raw?.ContainsKey(key) == true;
            bool isInOnline = online.Raw?.ContainsKey(key) == true;

            if (JsonNode.DeepEquals(k, m) || JsonNode.DeepEquals(m, o))
            {
                if (isInOnline) merged[key] = online.Raw![key]?.DeepClone();
                continue;
            }
            if (JsonNode.DeepEquals(k, o))
            {
                if (isInMine) merged[key] = mine.Raw![key]?.DeepClone();
                continue;
            }
            if (isObjectMap && m is JsonObject { } mineGroup && o is JsonObject { } onlineGroup && mineGroup[ObjectsProperty] is JsonObject && onlineGroup[ObjectsProperty] is JsonObject)
            {
                merged[key] = MergeGroup(known.In(key), mine.In(key), online.In(key), overlaps);
                continue;
            }

            var kept = isInMine ? mine.Raw![key] : online.Raw![key];
            merged[key] = kept?.DeepClone();
            overlaps.Add(NameOf(kept as JsonObject));
        }
        return merged;
    }

    private static JsonObject MergeGroup(Version known, Version mine, Version online, List<string> overlaps)
    {
        var (k, m, o) = (WithoutChildren(known.Normal), WithoutChildren(mine.Normal), WithoutChildren(online.Normal));
        bool isMineChanged = !JsonNode.DeepEquals(k, m);
        if (isMineChanged && !JsonNode.DeepEquals(k, o) && !JsonNode.DeepEquals(m, o)) overlaps.Add(NameOf(mine.Raw));
        var group = (JsonObject)(isMineChanged ? mine : online).Raw!.DeepClone();
        group[ObjectsProperty] = MergeEntries(known.In(ObjectsProperty), mine.In(ObjectsProperty), online.In(ObjectsProperty), overlaps, isObjectMap: true);
        return group;
    }

    private static Dictionary<(string Pack, string Path), StageShareModRef> MergeFiles(List<StageShareModRef>? known, List<StageShareModRef>? mine, List<StageShareModRef>? online)
    {
        var (k, m, o) = (ByPath(known), ByPath(mine), ByPath(online));
        Dictionary<(string, string), StageShareModRef> merged = [];
        foreach (var key in o.Keys.Concat(m.Keys).Distinct())
        {
            var (before, local, remote) = (k.GetValueOrDefault(key), m.GetValueOrDefault(key), o.GetValueOrDefault(key));
            var kept = IsSameFile(before, local) ? remote : IsSameFile(before, remote) ? local : local ?? remote;
            if (kept != null) merged[key] = kept;
        }
        return merged;
    }

    private static Dictionary<(string Pack, string Path), StageShareModRef> ByPath(List<StageShareModRef>? files)
        => (files ?? []).GroupBy(f => (f.ModpackId, f.GamePath)).ToDictionary(g => g.Key, g => g.First());

    private static bool IsSameFile(StageShareModRef? left, StageShareModRef? right)
        => left == null || right == null
            ? left == right
            : string.Equals(left.Hash, right.Hash, StringComparison.OrdinalIgnoreCase) && string.Equals(left.SourceGamePath, right.SourceGamePath, StringComparison.OrdinalIgnoreCase);

    private static void RestoreUsedModpacks(JsonObject objects, JsonObject modpacks, Dictionary<(string Pack, string Path), StageShareModRef> files,
        (Version Version, StageSharePlaintextV1 Content)[] sources)
    {
        foreach (string id in UsedModpacks(objects).Distinct(StringComparer.Ordinal).Where(id => !modpacks.ContainsKey(id)))
        {
            foreach (var (version, content) in sources)
            {
                if ((version.Raw![ModpacksProperty] as JsonObject)?[id] is not JsonObject pack) continue;
                modpacks[id] = pack.DeepClone();
                foreach (var file in (content.ModFiles ?? []).Where(f => string.Equals(f.ModpackId, id, StringComparison.Ordinal))) files.TryAdd((file.ModpackId, file.GamePath), file);
                break;
            }
        }
    }

    private static IEnumerable<string> UsedModpacks(JsonObject objects)
    {
        foreach (var definition in objects.Select(o => o.Value).OfType<JsonObject>())
        {
            if (TryReadText(definition[ModpackIdProperty], out string? id)) yield return id;
            if (definition[ObjectsProperty] is not JsonObject children) continue;
            foreach (string nested in UsedModpacks(children)) yield return nested;
        }
    }

    private static bool IsSame(Version left, StageSharePlaintextV1 leftContent, Version right, StageSharePlaintextV1 rightContent)
    {
        var (files, others) = (ByPath(leftContent.ModFiles), ByPath(rightContent.ModFiles));
        return JsonNode.DeepEquals(left.Normal, right.Normal) && files.Count == others.Count
            && files.All(f => others.TryGetValue(f.Key, out var other) && IsSameFile(f.Value, other));
    }

    private static IEnumerable<string> KeysOf(params JsonObject?[] objects)
        => objects.OfType<JsonObject>().SelectMany(o => o.Select(p => p.Key)).Distinct(StringComparer.Ordinal).ToList();

    private static JsonObject? WithoutChildren(JsonObject? group)
    {
        if (group?.DeepClone() is not JsonObject copy) return null;
        copy.Remove(ObjectsProperty);
        return copy;
    }

    private static string NameOf(JsonObject? definition) => TryReadText(definition?[NameProperty], out string? name) ? name : string.Empty;

    private static bool TryReadText(JsonNode? node, [NotNullWhen(true)] out string? text)
    {
        text = null;
        return node is JsonValue value && value.TryGetValue(out text) && !string.IsNullOrWhiteSpace(text);
    }
}
