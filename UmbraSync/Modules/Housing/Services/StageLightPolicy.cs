using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UmbraSync.Modules.Housing.Services;

public static class StageLightPolicy
{
    public const float MaxShadowRange = 50f;

    private const string ObjectsProperty = "Objects";
    private const string TypeProperty = "Type";
    private const string LightType = "Light";
    private const string GroupType = "Group";
    private const string ShapeProperty = "Shape";
    private const string AmbientShape = "Ambient";
    private const string RangeProperty = "Range";
    private const string ShadowPlaneNearProperty = "ShadowPlaneNear";
    private const string ShadowPlaneFarProperty = "ShadowPlaneFar";
    private const string CharacterShadowRangeProperty = "CharacterShadowRange";
    private const float DefaultRange = 15f;
    private const float DefaultShadowPlaneNear = 0.25f;
    private const float DefaultShadowPlaneFar = 100f;
    private const float DefaultCharacterShadowRange = 50f;

    public static int ClampShadowRanges(JsonNode? root)
        => root is JsonObject rootObject && rootObject[ObjectsProperty] is JsonObject objects ? ClampObjects(objects) : 0;

    private static int ClampObjects(JsonObject objects)
    {
        int adjusted = 0;
        foreach (var (_, node) in objects)
        {
            if (node is not JsonObject obj) continue;
            string? type = ReadString(obj, TypeProperty);
            if (string.Equals(type, GroupType, StringComparison.Ordinal))
            {
                if (obj[ObjectsProperty] is JsonObject children)
                    adjusted += ClampObjects(children);
            }
            else if (string.Equals(type, LightType, StringComparison.Ordinal) && ClampLight(obj))
            {
                adjusted++;
            }
        }
        return adjusted;
    }

    private static bool ClampLight(JsonObject light)
    {
        if (IsAmbient(light)) return false;
        if (!TryReadNumber(light, RangeProperty, DefaultRange, out float range) || !(range > 0f)) return false;

        float limit = MathF.Min(range, MaxShadowRange);
        bool changed = false;

        if (TryReadNumber(light, ShadowPlaneFarProperty, DefaultShadowPlaneFar, out float far) && far > limit
            && TryReadNumber(light, ShadowPlaneNearProperty, DefaultShadowPlaneNear, out float near) && limit > near)
        {
            light[ShadowPlaneFarProperty] = limit;
            changed = true;
        }

        if (TryReadNumber(light, CharacterShadowRangeProperty, DefaultCharacterShadowRange, out float characterRange) && characterRange > limit)
        {
            light[CharacterShadowRangeProperty] = limit;
            changed = true;
        }

        return changed;
    }

    private static bool IsAmbient(JsonObject light)
    {
        if (light[ShapeProperty] is not JsonValue shape) return false;
        return shape.GetValueKind() switch
        {
            JsonValueKind.String => string.Equals(ReadString(light, ShapeProperty), AmbientShape, StringComparison.OrdinalIgnoreCase),
            JsonValueKind.Number => TryReadNumber(light, ShapeProperty, -1f, out float index) && index == 0f,
            _ => false,
        };
    }

    private static string? ReadString(JsonObject obj, string name)
        => obj[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static bool TryReadNumber(JsonObject obj, string name, float fallback, out float number)
    {
        number = fallback;
        if (!obj.TryGetPropertyValue(name, out JsonNode? node)) return true;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number) return false;
        return float.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }
}
