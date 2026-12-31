using System.Numerics;
using System.Text.Json;

namespace UmbraSync.Modules.Housing.Services;

[Flags]
public enum NpcParts
{
    None = 0,
    Name = 1,
    Appearance = 2,
    Mods = 4,
    Look = Appearance | Mods,
    Spot = 8,
    Facing = 16,
    Pose = 32,
    Actions = 64,
    Switch = 128,
}

public sealed record NpcMergeResult(List<HousingNpcEntry> Entries, IReadOnlyList<string> Overlaps, IReadOnlyList<string> Restored, bool AddsNothing);

public sealed record NpcSceneChanges(IReadOnlyList<HousingNpcEntry> Added, IReadOnlyList<string> Removed, IReadOnlyList<(HousingNpcEntry Entry, NpcParts Parts)> Changed)
{
    public bool IsEmpty => Added.Count + Removed.Count + Changed.Count == 0;
}

public sealed record NpcExchange(string Title, IReadOnlyList<HousingNpcEntry> Snapshot, IReadOnlyList<HousingNpcEntry> Mine, IReadOnlyList<HousingNpcEntry> Merged);

public static class NpcSceneMerge
{
    private static readonly NpcParts[] Units = [NpcParts.Name, NpcParts.Look, NpcParts.Spot, NpcParts.Facing, NpcParts.Pose, NpcParts.Actions, NpcParts.Switch];

    public static NpcMergeResult Merge(IReadOnlyList<HousingNpcEntry> known, IReadOnlyList<HousingNpcEntry> mine, IReadOnlyList<HousingNpcEntry> online)
    {
        var (before, local, remote) = (ById(known), ById(mine), ById(online));
        List<HousingNpcEntry> merged = [];
        List<string> overlaps = [];
        List<string> restored = [];
        bool addsNothing = true;
        foreach (string id in remote.Keys.Concat(local.Keys.Where(id => !remote.ContainsKey(id))))
        {
            var (k, m, o) = (before.GetValueOrDefault(id), local.GetValueOrDefault(id), remote.GetValueOrDefault(id));
            if (m != null && o != null)
            {
                var entry = StageNpcTransform.Clone(o);
                var (mineChanged, onlineChanged, differing) = (Differences(k, m), Differences(k, o), Differences(m, o));
                bool isOverlapping = false;
                foreach (var unit in Units.Where(unit => (differing & unit) != NpcParts.None && (mineChanged & unit) != NpcParts.None))
                {
                    isOverlapping |= (onlineChanged & unit) != NpcParts.None;
                    Copy(unit, m, entry);
                    addsNothing = false;
                }
                if (isOverlapping) overlaps.Add(m.DisplayName);
                merged.Add(entry);
                continue;
            }

            var only = (m ?? o)!;
            if (k != null)
            {
                bool isUntouched = Differences(k, only) == NpcParts.None;
                if (isUntouched)
                {
                    if (o != null) addsNothing = false;
                    continue;
                }
                restored.Add(only.DisplayName);
            }
            if (m != null) addsNothing = false;
            merged.Add(StageNpcTransform.Clone(only));
        }
        return new NpcMergeResult(merged, overlaps, restored, addsNothing);
    }

    public static List<HousingNpcEntry> InOnlineForm(IReadOnlyList<HousingNpcEntry> local, IReadOnlyList<HousingNpcEntry> localBase, IReadOnlyList<HousingNpcEntry> known, IReadOnlyList<HousingNpcEntry> light)
    {
        var (before, online, lighter) = (ById(localBase), ById(known), ById(light));
        List<HousingNpcEntry> entries = [];
        foreach (var entry in local)
        {
            var source = lighter.GetValueOrDefault(entry.Id) ?? entry;
            if (!before.TryGetValue(entry.Id, out var old) || !online.TryGetValue(entry.Id, out var last))
            {
                entries.Add(StageNpcTransform.Clone(source));
                continue;
            }
            var form = StageNpcTransform.Clone(last);
            Copy(Differences(old, entry), source, form);
            entries.Add(form);
        }
        return entries;
    }

    public static bool NeedsLightening(HousingNpcEntry entry, IReadOnlyList<HousingNpcEntry> localBase)
        => localBase.FirstOrDefault(e => string.Equals(e.Id, entry.Id, StringComparison.Ordinal)) is not { } old || (Differences(old, entry) & NpcParts.Mods) != NpcParts.None;

    public static (List<HousingNpcEntry> Entries, NpcSceneChanges Changes) Apply(IReadOnlyList<HousingNpcEntry> current, IReadOnlyList<HousingNpcEntry> snapshot,
        IReadOnlyList<HousingNpcEntry> mine, IReadOnlyList<HousingNpcEntry> merged)
    {
        var (before, sent, target) = (ById(snapshot), ById(mine), ById(merged));
        var present = current.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        List<HousingNpcEntry> entries = [];
        List<HousingNpcEntry> added = [];
        List<string> removed = [];
        List<(HousingNpcEntry, NpcParts)> changed = [];
        foreach (var entry in current)
        {
            var old = before.GetValueOrDefault(entry.Id);
            var edited = old == null ? NpcParts.None : Differences(old, entry);
            if (!target.TryGetValue(entry.Id, out var wanted))
            {
                if (old == null || edited != NpcParts.None) entries.Add(entry);
                else removed.Add(entry.Id);
                continue;
            }
            entries.Add(entry);
            if (old == null || !sent.TryGetValue(entry.Id, out var form)) continue;
            var parts = Differences(form, wanted) & ~edited;
            if (parts == NpcParts.None) continue;
            Copy(parts, StageNpcTransform.Clone(wanted), entry);
            changed.Add((entry, parts));
        }
        foreach (var entry in merged.Where(e => !present.Contains(e.Id) && !before.ContainsKey(e.Id)))
        {
            var copy = StageNpcTransform.Clone(entry);
            entries.Add(copy);
            added.Add(copy);
        }
        return (entries, new NpcSceneChanges(added, removed, changed));
    }

    public static List<HousingNpcEntry> WithoutPending(IReadOnlyList<HousingNpcEntry> synced, IReadOnlyList<HousingNpcEntry> localBase, IReadOnlyList<HousingNpcEntry> known,
        IReadOnlyList<HousingNpcEntry> merged, IReadOnlyList<HousingNpcEntry> online)
    {
        var (local, before, last, target) = (ById(synced), ById(localBase), ById(known), ById(merged));
        List<HousingNpcEntry> entries = [];
        foreach (var entry in online)
        {
            if (!target.TryGetValue(entry.Id, out var wanted))
            {
                entries.Add(StageNpcTransform.Clone(before.GetValueOrDefault(entry.Id) ?? entry));
                continue;
            }
            if (!local.TryGetValue(entry.Id, out var source)) continue;
            var form = StageNpcTransform.Clone(source);
            var pending = Differences(wanted, entry);
            var received = Differences(last.GetValueOrDefault(entry.Id), entry);
            foreach (var unit in Units.Where(unit => (pending & unit) != NpcParts.None))
                Copy(unit, (received & unit) == NpcParts.None && before.TryGetValue(entry.Id, out var old) ? old : entry, form);
            entries.Add(form);
        }
        return entries;
    }

    public static bool LosesOriginals(IReadOnlyList<HousingNpcEntry> mine, IReadOnlyList<HousingNpcEntry> merged)
    {
        var target = ById(merged);
        return mine.Any(e => !target.TryGetValue(e.Id, out var wanted) || (Differences(e, wanted) & NpcParts.Look) != NpcParts.None);
    }

    public static bool IsSame(IReadOnlyList<HousingNpcEntry> left, IReadOnlyList<HousingNpcEntry> right)
    {
        var known = ById(right);
        return left.Count == right.Count && left.All(e => known.TryGetValue(e.Id, out var other) && Differences(e, other) == NpcParts.None);
    }

    public static NpcParts Differences(HousingNpcEntry? left, HousingNpcEntry? right)
    {
        if (ReferenceEquals(left, right)) return NpcParts.None;
        if (left == null || right == null) return NpcParts.Name | NpcParts.Look | NpcParts.Spot | NpcParts.Facing | NpcParts.Pose | NpcParts.Actions | NpcParts.Switch;

        var parts = NpcParts.None;
        if (!string.Equals(left.DisplayName, right.DisplayName, StringComparison.Ordinal)) parts |= NpcParts.Name;
        if (!IsSame(left.Appearance, right.Appearance)) parts |= NpcParts.Appearance;
        if (!IsSame(left.LiveData, right.LiveData)) parts |= NpcParts.Mods;
        if (SpotOf(left) != SpotOf(right)) parts |= NpcParts.Spot;
        if (left.FacePlayer != right.FacePlayer) parts |= NpcParts.Facing;
        if (left.IsOff != right.IsOff) parts |= NpcParts.Switch;
        if (!string.Equals(left.PoseKey ?? string.Empty, right.PoseKey ?? string.Empty, StringComparison.Ordinal)) parts |= NpcParts.Pose;
        if (left.Looping != right.Looping || left.LoopDelay.CompareTo(right.LoopDelay) != 0 || !IsSame(left.Actions, right.Actions)) parts |= NpcParts.Actions;
        return parts;
    }

    public static void MakeIdsUnique(IReadOnlyList<HousingNpcEntry> entries)
    {
        HashSet<string> taken = new(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            string id = entry.Id ?? string.Empty;
            int copies = 1;
            while (!taken.Add(id)) id = $"{entry.Id}-{++copies}";
            entry.Id = id;
        }
    }

    public static IReadOnlyDictionary<string, string> MatchIds(IReadOnlyList<HousingNpcEntry> local, IReadOnlyList<HousingNpcEntry> online)
    {
        Dictionary<string, string> matches = new(StringComparer.Ordinal);
        var known = online.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var lost = local.Where(e => !known.Contains(e.Id)).ToList();
        if (lost.Count == 0) return matches;

        var kept = local.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var free = online.Where(e => !kept.Contains(e.Id)).ToList();
        foreach (var ignored in new[] { NpcParts.None, NpcParts.Mods, NpcParts.Mods | NpcParts.Spot | NpcParts.Facing | NpcParts.Pose | NpcParts.Actions | NpcParts.Switch })
        {
            foreach (var entry in lost.Where(e => !matches.ContainsKey(e.Id)))
            {
                int index = free.FindIndex(o => (Differences(entry, o) & ~ignored) == NpcParts.None);
                if (index < 0) continue;
                matches[entry.Id] = free[index].Id;
                free.RemoveAt(index);
            }
        }
        return matches;
    }

    private static void Copy(NpcParts parts, HousingNpcEntry from, HousingNpcEntry to)
    {
        if ((parts & NpcParts.Name) != NpcParts.None) to.DisplayName = from.DisplayName;
        if ((parts & NpcParts.Appearance) != NpcParts.None) to.Appearance = from.Appearance;
        if ((parts & NpcParts.Mods) != NpcParts.None) to.LiveData = from.LiveData;
        if ((parts & NpcParts.Spot) != NpcParts.None) (to.X, to.Y, to.Z, to.Rotation) = (from.X, from.Y, from.Z, from.Rotation);
        if ((parts & NpcParts.Facing) != NpcParts.None) to.FacePlayer = from.FacePlayer;
        if ((parts & NpcParts.Switch) != NpcParts.None) to.IsOff = from.IsOff;
        if ((parts & NpcParts.Pose) != NpcParts.None) to.PoseKey = from.PoseKey;
        if ((parts & NpcParts.Actions) != NpcParts.None) (to.Actions, to.Looping, to.LoopDelay) = (from.Actions, from.Looping, from.LoopDelay);
    }

    private static Vector4 SpotOf(HousingNpcEntry entry) => new(entry.X, entry.Y, entry.Z, entry.Rotation);

    private static Dictionary<string, HousingNpcEntry> ById(IEnumerable<HousingNpcEntry> entries)
    {
        Dictionary<string, HousingNpcEntry> byId = new(StringComparer.Ordinal);
        foreach (var entry in entries) byId.TryAdd(entry.Id, entry);
        return byId;
    }

    private static bool IsSame<T>(T left, T right)
        => ReferenceEquals(left, right) || JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
}
