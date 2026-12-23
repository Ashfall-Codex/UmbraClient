using MessagePack;
using System.Buffers;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Enum;
using UmbraSync.Utils;

namespace UmbraSync.Modules.Housing.Services;

public enum StageNpcBuildError
{
    None,
    TooMany,
    TooManyActions,
    TooManyFiles,
    ModsTooLarge,
    TooLarge,
    TooSpread,
    InvalidPosition,
}

public sealed record StageNpcBuildResult(byte[]? Block, StageNpcBuildError Error, int Count);

public sealed record StageNpcDecodeResult(List<HousingNpcEntry> Entries, int Rejected, int TerritoryId, long ModBytes);

public static class StageNpcCodec
{
    private const int FormatVersion = 1;
    private const float DistanceTolerance = 0.5f;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        MaxDepth = 16,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static StageNpcBuildResult Encode(IReadOnlyList<HousingNpcEntry> worldEntries, Vector3 t, Quaternion r, float scale,
        int territoryId, long modBytes)
    {
        if (worldEntries.Count == 0) return new StageNpcBuildResult(null, StageNpcBuildError.None, 0);
        if (worldEntries.Count > StageNpcLimits.MaxPublished) return Failed(StageNpcBuildError.TooMany);
        if (!StageNpcTransform.IsValid(t, r, scale)) return Failed(StageNpcBuildError.InvalidPosition);

        var entries = worldEntries.Select(PrepareForSharing).ToList();
        if (entries.Exists(entry => !HasFiniteNumbers(entry))) return Failed(StageNpcBuildError.InvalidPosition);
        if (entries.Exists(entry => !HasBoundedActions(entry))) return Failed(StageNpcBuildError.TooManyActions);

        var center = StageNpcTransform.Center(entries);
        if (entries.Exists(entry => Reach(entry, center) > StageNpcLimits.MaxDistance)) return Failed(StageNpcBuildError.TooSpread);

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries) files.UnionWith(FileHashes(entry));
        if (files.Count > StageNpcLimits.MaxFiles) return Failed(StageNpcBuildError.TooManyFiles);
        if (modBytes > StageNpcLimits.MaxModBytes) return Failed(StageNpcBuildError.ModsTooLarge);

        var block = new StageNpcBlockV1 { FormatVersion = FormatVersion, ModBytes = Math.Max(0, modBytes), TerritoryId = territoryId };
        foreach (var entry in entries)
        {
            string json = JsonSerializer.Serialize(StageNpcTransform.ToLocal(entry, t, r, scale), JsonOptions);
            if (Encoding.UTF8.GetByteCount(json) > StageNpcLimits.MaxEntryBytes) return Failed(StageNpcBuildError.TooLarge);
            block.Entries.Add(json);
        }

        byte[] bytes = MessagePackSerializer.Serialize(block);
        return bytes.Length > StageNpcLimits.MaxBlockBytes
            ? Failed(StageNpcBuildError.TooLarge)
            : new StageNpcBuildResult(bytes, StageNpcBuildError.None, entries.Count);
    }

    public static StageNpcDecodeResult? Decode(byte[] block, Vector3 t, Quaternion r, float scale)
    {
        if (block == null || block.Length is 0 or > StageNpcLimits.MaxBlockBytes) return null;
        if (!StageNpcTransform.IsValid(t, r, scale)) return null;

        List<byte[]?> documents;
        int rejected = 0;
        int territoryId = 0;
        long modBytes = 0;
        try
        {
            documents = ReadBlock(block, ref rejected, ref modBytes, ref territoryId);
        }
        catch (Exception)
        {
            return null;
        }

        var entries = new List<HousingNpcEntry>(documents.Count);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (byte[]? document in documents)
        {
            var entry = document == null ? null : ReadEntry(document, t, r, scale);
            if (entry == null || !TryReserveFiles(files, entry))
            {
                rejected++;
                continue;
            }
            entries.Add(entry);
        }

        rejected += RemoveStrays(entries);
        return new StageNpcDecodeResult(entries, rejected, territoryId, Math.Max(0, modBytes));
    }

    public static CharacterData? ForSharing(CharacterData? data)
    {
        if (data == null) return null;

        var shared = new CharacterData
        {
            HeelsData = data.HeelsData ?? string.Empty,
            ManipulationData = data.ManipulationData ?? string.Empty,
        };
        if (data.GlamourerData?.GetValueOrDefault(ObjectKind.Player) is { Length: > 0 } glamourer)
            shared.GlamourerData[ObjectKind.Player] = glamourer;
        if (data.CustomizePlusData?.GetValueOrDefault(ObjectKind.Player) is { Length: > 0 } customizePlus)
            shared.CustomizePlusData[ObjectKind.Player] = customizePlus;
        if (data.FileReplacements?.GetValueOrDefault(ObjectKind.Player) is { Count: > 0 } replacements)
            shared.FileReplacements[ObjectKind.Player] = StageNpcTransform.Clone(replacements);
        return shared;
    }

    private static StageNpcBuildResult Failed(StageNpcBuildError error) => new(null, error, 0);

    private static HousingNpcEntry PrepareForSharing(HousingNpcEntry entry)
    {
        var copy = StageNpcTransform.Clone(entry);
        copy.MigrateLegacyToActions();
        RemovePrivateFields(copy);
        return copy;
    }

    private static void RemovePrivateFields(HousingNpcEntry entry)
    {
        entry.DisplayName = string.Empty;
        entry.LiveData = ForSharing(entry.LiveData);
        entry.Emote = 0;
        entry.EmoteLoop = false;
        entry.Waypoints = [];
        entry.Run = false;
    }

    private static List<byte[]?> ReadBlock(byte[] block, ref int rejected, ref long modBytes, ref int territoryId)
    {
        var reader = new MessagePackReader(block);
        int fields = reader.ReadArrayHeader();
        if (fields < 2 || reader.ReadInt32() != FormatVersion) throw new InvalidDataException();

        int count = reader.ReadArrayHeader();
        var documents = new List<byte[]?>(Math.Min(count, StageNpcLimits.MaxReceived));
        for (int i = 0; i < count; i++)
        {
            ReadOnlySequence<byte>? text = reader.ReadStringSequence();
            if (i >= StageNpcLimits.MaxReceived)
                rejected++;
            else
                documents.Add(text is { Length: > 0 and <= StageNpcLimits.MaxEntryBytes } json ? json.ToArray() : null);
        }

        if (fields > 2) modBytes = reader.ReadInt64();
        if (fields > 3) territoryId = reader.ReadInt32();
        return documents;
    }

    private static HousingNpcEntry? ReadEntry(byte[] json, Vector3 t, Quaternion r, float scale)
    {
        try
        {
            var entry = JsonSerializer.Deserialize<HousingNpcEntry>(json, JsonOptions);
            if (entry == null || !HasExpectedShape(entry)) return null;

            GamePathPolicy.Sanitize(entry.LiveData);
            RemovePrivateFields(entry);
            entry.Id = Guid.NewGuid().ToString("N");
            foreach (var replacement in PlayerReplacements(entry))
            {
                if (!FileHash.IsBlake3(replacement.Blake3)) replacement.Blake3 = string.Empty;
            }

            if (!HasFiniteNumbers(entry)) return null;
            var world = StageNpcTransform.ToWorld(entry, t, r, scale);
            return HasFiniteNumbers(world) ? world : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool HasExpectedShape(HousingNpcEntry entry)
    {
        entry.Appearance ??= new NpcAppearance();
        entry.Actions ??= [];
        entry.PoseKey ??= string.Empty;
        if (entry.PoseKey.Length > StageNpcLimits.MaxPoseKeyLength) return false;
        if (entry.Appearance.ModelCharaId < 0) return false;
        if (entry.Appearance.Customize is { Length: > StageNpcLimits.MaxCustomizeBytes }) return false;
        if (entry.Appearance.Equipment is { Length: > StageNpcLimits.MaxEquipmentPieces }) return false;

        foreach (NpcAction? action in entry.Actions)
        {
            switch (action)
            {
                case null:
                    return false;
                case NpcPathAction path:
                    path.Points ??= [];
                    if (path.Points.Exists(point => point is null)) return false;
                    break;
                case NpcTimelineAction timeline:
                    timeline.TimelineIds ??= [];
                    break;
            }
        }
        return HasBoundedActions(entry);
    }

    private static bool HasBoundedActions(HousingNpcEntry entry)
        => entry.Actions.Count <= StageNpcLimits.MaxActions
            && entry.Actions.TrueForAll(action => action switch
            {
                NpcPathAction path => path.Points.Count <= StageNpcLimits.MaxPathPoints,
                NpcTimelineAction timeline => timeline.TimelineIds.Count <= StageNpcLimits.MaxTimelineIds,
                _ => true,
            });

    private static bool HasFiniteNumbers(HousingNpcEntry entry)
        => float.IsFinite(entry.Rotation)
            && float.IsFinite(entry.LoopDelay)
            && StageNpcTransform.Positions(entry).All(IsAcceptablePosition)
            && entry.Actions.TrueForAll(action => action switch
            {
                NpcEmoteAction emote => float.IsFinite(emote.Duration),
                NpcMovementAction movement => float.IsFinite(movement.CustomSpeed),
                NpcPathAction path => path.Points.TrueForAll(point => float.IsFinite(point.CustomSpeed)),
                NpcRotationAction rotation => float.IsFinite(rotation.TargetRotation),
                NpcWaitAction wait => float.IsFinite(wait.Duration),
                NpcTimelineAction timeline => float.IsFinite(timeline.Duration),
                _ => true,
            });

    private static bool IsAcceptablePosition(Vector3 position)
        => StageNpcTransform.IsFinite(position)
            && MathF.Abs(position.X) <= StageNpcLimits.MaxCoordinate
            && MathF.Abs(position.Y) <= StageNpcLimits.MaxCoordinate
            && MathF.Abs(position.Z) <= StageNpcLimits.MaxCoordinate;

    private static List<FileReplacementData> PlayerReplacements(HousingNpcEntry entry)
        => entry.LiveData?.FileReplacements.GetValueOrDefault(ObjectKind.Player) ?? [];

    private static IEnumerable<string> FileHashes(HousingNpcEntry entry)
        => PlayerReplacements(entry)
            .Where(replacement => string.IsNullOrEmpty(replacement.FileSwapPath) && !string.IsNullOrEmpty(replacement.Hash))
            .Select(replacement => replacement.Hash);

    private static bool TryReserveFiles(HashSet<string> files, HousingNpcEntry entry)
    {
        var added = FileHashes(entry).Where(hash => !files.Contains(hash)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (files.Count + added.Count > StageNpcLimits.MaxFiles) return false;
        files.UnionWith(added);
        return true;
    }

    private static float Reach(HousingNpcEntry entry, Vector3 center)
        => StageNpcTransform.Positions(entry).Max(position => Vector3.Distance(position, center));

    private static int RemoveStrays(List<HousingNpcEntry> entries)
    {
        int removed = 0;
        while (entries.Count > 0)
        {
            var center = StageNpcTransform.Center(entries);
            var farthest = entries.MaxBy(entry => Reach(entry, center))!;
            if (Reach(farthest, center) <= StageNpcLimits.MaxDistance + DistanceTolerance) break;
            entries.Remove(farthest);
            removed++;
        }
        return removed;
    }
}
