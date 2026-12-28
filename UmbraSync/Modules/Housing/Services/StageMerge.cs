using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UmbraSync.Modules.Housing.Services;

public sealed record StageMergeResult(StageSharePlaintextV1 Content, IReadOnlyList<string> Overlaps, IReadOnlyList<string> Moved, IReadOnlyList<string> Restored, IReadOnlySet<string> Relocated, bool AddsNothing, bool MatchesMine);

public static class StageMerge
{
    private const string ObjectsProperty = "Objects";
    private const string ModpacksProperty = "EmbeddedModpacks";
    private const string InfoProperty = "Info";
    private const string FormatProperty = "FormatVersion";
    private const string ModpackIdProperty = "ModpackId";
    private const string NameProperty = "DisplayName";
    private const char PathSeparator = '/';
    private static readonly string[] KindProperties = ["Type", NameProperty, "ModelGamePath", ModpackIdProperty];
    private static readonly string[] PlacementProperties = ["Position", "RotationPitchYawRollDegrees", "Scale", ObjectsProperty];

    private readonly record struct Version(JsonObject? Raw, JsonObject? Normal)
    {
        public Version In(string property) => new(Raw?[property] as JsonObject, Normal?[property] as JsonObject);
    }

    private sealed class ObjectMoves
    {
        public ObjectMoves(JsonObject? known, JsonObject? mine, JsonObject? online, IReadOnlySet<string>? relocated)
        {
            var before = Flatten(known, string.Empty).ToList();
            var (local, remote) = (Flatten(mine, string.Empty).ToList(), Flatten(online, string.Empty).ToList());
            var (inMine, inOnline) = (FindMoved(before, local), FindMoved(before, remote));
            var remotePaths = remote.Select(o => o.Path).ToHashSet(StringComparer.Ordinal);
            var localPaths = local.Select(o => o.Path).ToHashSet(StringComparer.Ordinal);
            Mine = [.. inMine.Keys];
            Online = [.. inOnline.Keys, .. (relocated ?? new HashSet<string>(StringComparer.Ordinal)).Where(path => !remotePaths.Contains(path))];
            Relocated.UnionWith(inOnline.Keys);
            foreach (var (path, _, definition) in before)
            {
                bool isDeletedHere = !localPaths.Contains(path) && !inMine.ContainsKey(path) && inOnline.ContainsKey(path);
                bool isDeletedOnline = !Online.Contains(path) && !remotePaths.Contains(path) && inMine.ContainsKey(path);
                if (isDeletedHere || isDeletedOnline) Restored.Add(NameOf(definition));
                if (!inMine.TryGetValue(path, out string? added) || !Online.Contains(path)) continue;
                Duplicates.Add(added);
                Names.Add(NameOf(definition));
            }
            Relocated.UnionWith(Duplicates);
        }

        public HashSet<string> Mine { get; }
        public HashSet<string> Online { get; }
        public HashSet<string> Duplicates { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Relocated { get; } = new(StringComparer.Ordinal);
        public List<string> Names { get; } = [];
        public List<string> Restored { get; } = [];

        private static Dictionary<string, string> FindMoved(List<(string Path, string Key, JsonObject Definition)> before, List<(string Path, string Key, JsonObject Definition)> after)
        {
            var knownPaths = before.Select(o => o.Path).ToHashSet(StringComparer.Ordinal);
            var knownKeys = before.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
            var paths = after.Select(o => o.Path).ToHashSet(StringComparer.Ordinal);
            var added = after.Where(o => !knownPaths.Contains(o.Path) && IsSingle(o.Definition)).ToList();
            var created = added.Where(o => !knownKeys.Contains(o.Key)).ToList();
            var gone = before.Where(o => IsSingle(o.Definition) && !paths.Contains(o.Path)).ToList();

            Dictionary<string, string> moved = new(StringComparer.Ordinal);
            HashSet<string> taken = new(StringComparer.Ordinal);
            Pair(gone, added, o => o.Key, moved, taken);
            Pair(gone, created, o => ContentOf(o.Definition), moved, taken);
            Pair(gone, created, o => KindOf(o.Definition), moved, taken, elsewhereOnly: true);
            return moved;
        }

        private static void Pair(List<(string Path, string Key, JsonObject Definition)> gone, List<(string Path, string Key, JsonObject Definition)> added,
            Func<(string Path, string Key, JsonObject Definition), string> traitOf, Dictionary<string, string> moved, HashSet<string> taken, bool elsewhereOnly = false)
        {
            var candidates = added.Where(o => !taken.Contains(o.Path)).GroupBy(traitOf, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(o => o.Path).ToList(), StringComparer.Ordinal);
            foreach (var item in gone.Where(o => !moved.ContainsKey(o.Path)))
            {
                if (!candidates.TryGetValue(traitOf(item), out var matches)) continue;
                int index = matches.FindIndex(path => !elsewhereOnly || !string.Equals(ParentOf(path), ParentOf(item.Path), StringComparison.Ordinal));
                if (index < 0) continue;
                string match = matches[index];
                matches.RemoveAt(index);
                moved[item.Path] = match;
                taken.Add(match);
            }
        }

        private static string ParentOf(string path) => path[..(path.LastIndexOf(PathSeparator) + 1)];

        private static string KindOf(JsonObject definition) => string.Join('\n', KindProperties.Select(property => definition[property]?.ToJsonString()));

        private static bool IsSingle(JsonObject definition) => definition[ObjectsProperty] is not JsonObject { Count: > 0 };

        private static string ContentOf(JsonObject definition)
        {
            var copy = (JsonObject)definition.DeepClone();
            foreach (string property in PlacementProperties) copy.Remove(property);
            return copy.ToJsonString();
        }

        private static IEnumerable<(string Path, string Key, JsonObject Definition)> Flatten(JsonObject? objects, string parent)
        {
            foreach (var (key, value) in objects ?? [])
            {
                if (value is not JsonObject definition) continue;
                yield return (parent + key, key, definition);
                foreach (var nested in Flatten(definition[ObjectsProperty] as JsonObject, parent + key + PathSeparator)) yield return nested;
            }
        }
    }

    public static StageMergeResult? Merge(StageSharePlaintextV1 known, StageSharePlaintextV1 mine, StageSharePlaintextV1 online, Func<string, string?> normalize,
        IReadOnlySet<string>? relocated = null)
    {
        if (Read(known, normalize) is not { } baseVersion || Read(mine, normalize) is not { } mineVersion || Read(online, normalize) is not { } onlineVersion) return null;

        List<string> overlaps = [];
        var root = MergeEntries(baseVersion, mineVersion, onlineVersion, [], null, name => name is ObjectsProperty or ModpacksProperty or InfoProperty or FormatProperty);
        root[FormatProperty] = Math.Max(StageDefinitionRewriter.ReadFormatVersion(mineVersion.Raw!), StageDefinitionRewriter.ReadFormatVersion(onlineVersion.Raw!));
        root[InfoProperty] = MergeEntries(baseVersion.In(InfoProperty), mineVersion.In(InfoProperty), onlineVersion.In(InfoProperty), [], null);
        var knownObjects = baseVersion.In(ObjectsProperty).Normal;
        var moves = new ObjectMoves(knownObjects, mineVersion.In(ObjectsProperty).Normal, onlineVersion.In(ObjectsProperty).Normal, relocated);
        var objects = MergeEntries(baseVersion.In(ObjectsProperty), mineVersion.In(ObjectsProperty), onlineVersion.In(ObjectsProperty), overlaps, moves);
        root[ObjectsProperty] = objects;
        var modpacks = MergeEntries(baseVersion.In(ModpacksProperty), mineVersion.In(ModpacksProperty), onlineVersion.In(ModpacksProperty), overlaps, null);
        root[ModpacksProperty] = modpacks;

        var files = MergeFiles(modpacks, (baseVersion, known), (mineVersion, mine), (onlineVersion, online), overlaps);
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
        content.LightTextures = [.. online.LightTextures ?? [], .. mine.LightTextures ?? [], .. known.LightTextures ?? []];
        content.LightTextures = content.GetLightMarks() is { Count: > 0 } marks ? [.. marks] : null;
        if (Read(content, normalize) is not { } merged) return null;
        return new StageMergeResult(content, [.. overlaps.Distinct(StringComparer.Ordinal)], [.. moves.Names.Distinct(StringComparer.Ordinal)], [.. moves.Restored.Distinct(StringComparer.Ordinal)], moves.Relocated,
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

    private static JsonObject MergeEntries(Version known, Version mine, Version online, List<string> overlaps, ObjectMoves? moves, Func<string, bool>? skips = null, string parent = "")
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
                if (!isInMine) continue;
                var local = mine.Raw![key]?.DeepClone();
                if (moves == null || !IsDuplicate(parent + key, local as JsonObject, k as JsonObject, moves.Duplicates)) merged[key] = local;
                continue;
            }
            if (moves != null && m is JsonObject { } mineGroup && o is JsonObject { } onlineGroup && mineGroup[ObjectsProperty] is JsonObject && onlineGroup[ObjectsProperty] is JsonObject)
            {
                merged[key] = MergeGroup(known.In(key), mine.In(key), online.In(key), overlaps, moves, parent + key + PathSeparator);
                continue;
            }
            if (moves != null && k is JsonObject before && isInMine != isInOnline)
            {
                var moved = isInMine ? moves.Online : moves.Mine;
                if (HasMoved(parent + key, before, moved))
                {
                    if (WithoutMoved(parent + key, before, (isInMine ? mine : online).In(key), moved, isInMine, overlaps, moves) is { } remainder) merged[key] = remainder;
                    continue;
                }
            }

            var kept = isInMine ? mine.Raw![key] : online.Raw![key];
            merged[key] = kept?.DeepClone();
            overlaps.Add(NameOf(kept as JsonObject));
        }
        return merged;
    }

    private static JsonObject MergeGroup(Version known, Version mine, Version online, List<string> overlaps, ObjectMoves moves, string path)
    {
        var (k, m, o) = (WithoutChildren(known.Normal), WithoutChildren(mine.Normal), WithoutChildren(online.Normal));
        bool isMineChanged = !JsonNode.DeepEquals(k, m);
        if (isMineChanged && !JsonNode.DeepEquals(k, o) && !JsonNode.DeepEquals(m, o)) overlaps.Add(NameOf(mine.Raw));
        var group = (JsonObject)(isMineChanged ? mine : online).Raw!.DeepClone();
        group[ObjectsProperty] = MergeEntries(known.In(ObjectsProperty), mine.In(ObjectsProperty), online.In(ObjectsProperty), overlaps, moves, parent: path);
        return group;
    }

    private static bool HasMoved(string path, JsonObject definition, HashSet<string> moved)
        => moved.Contains(path) || (definition[ObjectsProperty] as JsonObject)?.Any(c => c.Value is JsonObject child && HasMoved(path + PathSeparator + c.Key, child, moved)) == true;

    private static JsonObject? WithoutMoved(string path, JsonObject before, Version current, HashSet<string> moved, bool isMine, List<string> overlaps, ObjectMoves moves)
    {
        bool isMoved = moved.Contains(path);
        if (isMoved && isMine) moves.Relocated.Add(path);
        bool isGroup = before[ObjectsProperty] is JsonObject { Count: > 0 } || (current.Normal?[ObjectsProperty] as JsonObject)?.Count > 0;
        if (!JsonNode.DeepEquals(WithoutChildren(before), WithoutChildren(current.Normal)))
        {
            if (isMoved || isGroup) moves.Names.Add(NameOf(current.Raw));
            else overlaps.Add(NameOf(current.Raw));
            if (!isMoved && !isGroup) return (JsonObject)current.Raw!.DeepClone();
        }
        if (!isGroup || current.Raw?[ObjectsProperty] is not JsonObject children) return null;

        JsonObject kept = [];
        var old = before[ObjectsProperty] as JsonObject;
        foreach (string child in children.Select(c => c.Key))
        {
            string place = path + PathSeparator + child;
            JsonObject? remainder;
            if (old?[child] is JsonObject known)
            {
                remainder = WithoutMoved(place, known, current.In(ObjectsProperty).In(child), moved, isMine, overlaps, moves);
            }
            else
            {
                remainder = children[child]?.DeepClone() as JsonObject;
                if (isMine && IsDuplicate(place, remainder, null, moves.Duplicates)) continue;
            }
            if (remainder != null) kept[child] = remainder;
        }
        if (kept.Count == 0) return null;
        var group = (JsonObject)current.Raw.DeepClone();
        group[ObjectsProperty] = kept;
        return group;
    }

    private static bool IsDuplicate(string path, JsonObject? definition, JsonObject? before, HashSet<string> duplicates)
    {
        if (duplicates.Count == 0) return false;
        if (before == null && duplicates.Contains(path)) return true;
        if (definition?[ObjectsProperty] is not JsonObject { Count: > 0 } children) return false;
        var old = before?[ObjectsProperty] as JsonObject;
        foreach (string child in children.Select(c => c.Key).ToList())
        {
            if (IsDuplicate(path + PathSeparator + child, children[child] as JsonObject, old?[child] as JsonObject, duplicates)) children.Remove(child);
        }
        return before == null && children.Count == 0;
    }

    private static Dictionary<(string Pack, string Path), StageShareModRef> MergeFiles(JsonObject modpacks, (Version Version, StageSharePlaintextV1 Content) known,
        (Version Version, StageSharePlaintextV1 Content) mine, (Version Version, StageSharePlaintextV1 Content) online, List<string> overlaps)
    {
        var (k, m, o) = (ByPath(known.Content.ModFiles), ByPath(mine.Content.ModFiles), ByPath(online.Content.ModFiles));
        Dictionary<(string, string), StageShareModRef> merged = [];
        foreach (var pack in o.Keys.Concat(m.Keys).Distinct().GroupBy(key => key.Pack, StringComparer.Ordinal))
        {
            if (modpacks[pack.Key] is not JsonObject definition) continue;
            bool isInMine = HasModpack(mine.Version, pack.Key);
            Dictionary<(string Pack, string Path), StageShareModRef>? whole = null;
            if (HasModpack(known.Version, pack.Key) && isInMine != HasModpack(online.Version, pack.Key)) whole = isInMine ? m : o;
            if (whole == null && pack.Any(key => IsConflict(k.GetValueOrDefault(key), m.GetValueOrDefault(key), o.GetValueOrDefault(key))))
            {
                overlaps.Add(NameOf(definition));
                whole = m;
            }
            foreach (var key in pack)
            {
                var (local, remote) = (m.GetValueOrDefault(key), o.GetValueOrDefault(key));
                var kept = IsSameFile(k.GetValueOrDefault(key), local) ? remote : local;
                if (whole != null) kept = whole.GetValueOrDefault(key);
                if (kept != null) merged[key] = kept;
            }
        }
        return merged;
    }

    private static bool HasModpack(Version version, string id) => (version.Raw?[ModpacksProperty] as JsonObject)?.ContainsKey(id) == true;

    private static bool IsConflict(StageShareModRef? before, StageShareModRef? local, StageShareModRef? remote)
        => !IsSameFile(before, local) && !IsSameFile(before, remote) && !IsSameFile(local, remote);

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
