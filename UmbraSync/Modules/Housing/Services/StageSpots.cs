using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UmbraSync.Modules.Housing.Services;

public static class StageSpots
{
    private const string ObjectsProperty = "Objects";
    private const string TypeProperty = "Type";
    private const string GroupType = "Group";
    private const string DisabledProperty = "IsDisabled";
    private const string PositionProperty = "Position";
    private const string RotationProperty = "RotationPitchYawRollDegrees";
    private const string ScaleProperty = "Scale";

    public static IReadOnlyList<Vector3> Of(StageSharePlaintextV1 plaintext, bool includesOff = false)
    {
        float[] t = plaintext.Translation is { Length: 3 } ? plaintext.Translation : [0f, 0f, 0f];
        float[] r = plaintext.Rotation is { Length: 4 } ? plaintext.Rotation : [0f, 0f, 0f, 1f];
        float scale = plaintext.UniformScale <= 0f ? 1f : plaintext.UniformScale;
        return Of(Parse(plaintext.DefinitionJson), plaintext.NpcBlock, new Vector3(t[0], t[1], t[2]), new Quaternion(r[0], r[1], r[2], r[3]), scale, includesOff);
    }

    public static IReadOnlyList<Vector3> Of(JsonNode? definition, byte[]? npcBlock, Vector3 translation, Quaternion rotation, float scale, bool includesOff = false)
    {
        if (!StageNpcTransform.IsValid(translation, rotation, scale)) return [];
        var npcs = npcBlock is { Length: > 0 } && StageNpcCodec.Decode(npcBlock, translation, rotation, scale) is { } decoded
            ? decoded.Entries.Where(e => includesOff || !e.IsOff).SelectMany(StageNpcTransform.Positions)
            : [];
        return ArrivalRange.Thin(ObjectsOf(definition, translation, rotation, scale).Concat(npcs));
    }

    public static IEnumerable<Vector3> ObjectsOf(JsonNode? definition, Vector3 translation, Quaternion rotation, float scale)
        => ObjectsIn(definition as JsonObject, translation, Quaternion.Normalize(rotation), scale);

    public static Vector3? CenterOf(IReadOnlyList<Vector3> spots)
    {
        if (spots.Count == 0) return null;
        var middle = new Vector3(Median(spots.Select(s => s.X)), Median(spots.Select(s => s.Y)), Median(spots.Select(s => s.Z)));
        return spots.MinBy(s => Vector3.DistanceSquared(s, middle));
    }

    private static float Median(IEnumerable<float> values)
    {
        float[] sorted = [.. values.Order()];
        return sorted[sorted.Length / 2];
    }

    private static JsonNode? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<Vector3> ObjectsIn(JsonObject? parent, Vector3 translation, Quaternion rotation, float scale)
    {
        if (parent?[ObjectsProperty] is not JsonObject objects) yield break;
        foreach (var (_, node) in objects)
        {
            if (node is not JsonObject item || IsDisabled(item) || ReadVector(item, PositionProperty) is not { } local) continue;

            var position = translation + (scale * Vector3.Transform(local, rotation));
            if (!IsGroup(item))
            {
                yield return position;
                continue;
            }

            float childScale = scale * (ReadVector(item, ScaleProperty)?.X ?? 1f);
            foreach (var child in ObjectsIn(item, position, rotation * RotationOf(item), childScale)) yield return child;
        }
    }

    private static Quaternion RotationOf(JsonObject item)
    {
        var degrees = ReadVector(item, RotationProperty) ?? Vector3.Zero;
        return Quaternion.CreateFromYawPitchRoll(float.DegreesToRadians(degrees.Y), float.DegreesToRadians(degrees.X), float.DegreesToRadians(degrees.Z));
    }

    private static bool IsDisabled(JsonObject item) => item[DisabledProperty] is JsonValue value && value.TryGetValue(out bool disabled) && disabled;

    private static bool IsGroup(JsonObject item)
        => item[TypeProperty] is JsonValue value && value.TryGetValue(out string? type) && string.Equals(type, GroupType, StringComparison.Ordinal);

    private static Vector3? ReadVector(JsonObject item, string name)
        => item[name] is JsonObject vector && ReadNumber(vector, "X") is { } x && ReadNumber(vector, "Y") is { } y && ReadNumber(vector, "Z") is { } z
            ? new Vector3(x, y, z)
            : null;

    private static float? ReadNumber(JsonObject vector, string axis)
        => vector[axis] is JsonValue value && value.TryGetValue(out double wide) && float.IsFinite((float)wide) ? (float)wide : null;
}
