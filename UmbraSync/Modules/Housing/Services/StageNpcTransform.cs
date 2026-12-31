using System.Numerics;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Enum;

namespace UmbraSync.Modules.Housing.Services;

public static class StageNpcTransform
{
    private const float MinScale = 0.0001f;
    private const float MaxScale = 10_000f;
    private const float RouteStep = 5f;
    private const int MaxRouteSteps = 200;

    public static bool IsValid(Vector3 translation, Quaternion rotation, float scale)
    {
        float length = rotation.LengthSquared();
        return IsFinite(translation)
            && float.IsFinite(length) && length > 1e-6f
            && float.IsFinite(scale) && scale is >= MinScale and <= MaxScale;
    }

    public static bool IsFinite(Vector3 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public static HousingNpcEntry ToLocal(HousingNpcEntry e, Vector3 t, Quaternion r, float scale)
    {
        var rotation = Quaternion.Normalize(r);
        var inverse = Quaternion.Conjugate(rotation);
        var copy = Clone(e);
        Apply(copy, position => Vector3.Transform(position - t, inverse) / scale, -YawOf(rotation));
        return copy;
    }

    public static HousingNpcEntry ToWorld(HousingNpcEntry e, Vector3 t, Quaternion r, float scale)
    {
        var rotation = Quaternion.Normalize(r);
        var copy = Clone(e);
        Apply(copy, position => t + (scale * Vector3.Transform(position, rotation)), YawOf(rotation));
        return copy;
    }

    public static void MoveAll(IEnumerable<HousingNpcEntry> entries, Vector3 pivot, Vector3 delta, float yaw)
    {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        foreach (var entry in entries)
            Apply(entry, position => pivot + delta + Vector3.Transform(position - pivot, rotation), yaw);
    }

    public static Vector3 Center(IReadOnlyCollection<HousingNpcEntry> entries)
    {
        if (entries.Count == 0) return Vector3.Zero;

        double x = 0, y = 0, z = 0;
        foreach (var entry in entries)
        {
            x += entry.X;
            y += entry.Y;
            z += entry.Z;
        }
        return new Vector3((float)(x / entries.Count), (float)(y / entries.Count), (float)(z / entries.Count));
    }

    public static IEnumerable<Vector3> Positions(HousingNpcEntry entry)
    {
        yield return new Vector3(entry.X, entry.Y, entry.Z);
        foreach (var waypoint in (entry.Waypoints ?? []).OfType<NpcWaypoint>())
            yield return new Vector3(waypoint.X, waypoint.Y, waypoint.Z);
        foreach (var action in entry.Actions ?? [])
        {
            if (action is NpcMovementAction movement)
            {
                yield return new Vector3(movement.X, movement.Y, movement.Z);
            }
            else if (action is NpcPathAction path)
            {
                foreach (var point in (path.Points ?? []).OfType<NpcPathPoint>())
                    yield return new Vector3(point.X, point.Y, point.Z);
            }
        }
    }

    public static GroundElement ToGround(HousingNpcEntry entry) => new(entry.DisplayName, [.. Route(entry)]);

    public static IEnumerable<Vector3> Route(HousingNpcEntry entry)
    {
        List<Vector3> stops = [.. Positions(entry)];
        if (entry.Looping && stops.Count > 2) stops.Add(stops[1]);
        yield return stops[0];
        for (int i = 1; i < stops.Count; i++)
        {
            float length = Vector3.Distance(stops[i - 1], stops[i]);
            int steps = float.IsFinite(length) ? (int)Math.Clamp(MathF.Ceiling(length / RouteStep), 1f, MaxRouteSteps) : 1;
            for (int step = 1; step < steps; step++) yield return Vector3.Lerp(stops[i - 1], stops[i], step / (float)steps);
            yield return stops[i];
        }
    }

    public static float WrapAngle(float angle)
        => MathF.Abs(angle) <= MathF.PI ? angle : MathF.IEEERemainder(angle, MathF.Tau);

    public static HousingNpcEntry Clone(HousingNpcEntry entry) => new()
    {
        Id = entry.Id,
        DisplayName = entry.DisplayName,
        Appearance = Clone(entry.Appearance),
        LiveData = Clone(entry.LiveData),
        X = entry.X,
        Y = entry.Y,
        Z = entry.Z,
        Rotation = entry.Rotation,
        FacePlayer = entry.FacePlayer,
        IsOff = entry.IsOff,
        PoseKey = entry.PoseKey ?? string.Empty,
        Actions = (entry.Actions ?? []).Where(action => action != null).Select(Clone).ToList(),
        Looping = entry.Looping,
        LoopDelay = entry.LoopDelay,
        Emote = entry.Emote,
        EmoteLoop = entry.EmoteLoop,
        Waypoints = (entry.Waypoints ?? []).Where(waypoint => waypoint != null).Select(waypoint => new NpcWaypoint
        {
            X = waypoint.X,
            Y = waypoint.Y,
            Z = waypoint.Z,
            Emote = waypoint.Emote,
            PauseSeconds = waypoint.PauseSeconds,
        }).ToList(),
        Run = entry.Run,
    };

    private static NpcAppearance Clone(NpcAppearance? appearance)
    {
        if (appearance == null) return new NpcAppearance();
        return new NpcAppearance
        {
            Customize = [.. appearance.Customize ?? []],
            ModelCharaId = appearance.ModelCharaId,
            Equipment = (appearance.Equipment ?? []).Select(piece => piece == null
                ? new NpcEquipPiece()
                : new NpcEquipPiece { Id = piece.Id, Variant = piece.Variant, Stain0 = piece.Stain0, Stain1 = piece.Stain1 }).ToArray(),
            MainHand = Clone(appearance.MainHand),
            OffHand = Clone(appearance.OffHand),
            HideHeadgear = appearance.HideHeadgear,
            HideWeapon = appearance.HideWeapon,
            WeaponDrawn = appearance.WeaponDrawn,
            VisorToggled = appearance.VisorToggled,
        };
    }

    private static NpcWeapon? Clone(NpcWeapon? weapon) => weapon == null
        ? null
        : new NpcWeapon { Id = weapon.Id, Type = weapon.Type, Variant = weapon.Variant, Stain0 = weapon.Stain0, Stain1 = weapon.Stain1 };

    private static CharacterData? Clone(CharacterData? data) => data == null ? null : new CharacterData
    {
        CustomizePlusData = new Dictionary<ObjectKind, string>(data.CustomizePlusData ?? []),
        FileReplacements = (data.FileReplacements ?? []).ToDictionary(kind => kind.Key, kind => Clone(kind.Value)),
        GlamourerData = new Dictionary<ObjectKind, string>(data.GlamourerData ?? []),
        HeelsData = data.HeelsData ?? string.Empty,
        HonorificData = data.HonorificData ?? string.Empty,
        ManipulationData = data.ManipulationData ?? string.Empty,
        MoodlesData = data.MoodlesData ?? string.Empty,
        PetNamesData = data.PetNamesData ?? string.Empty,
    };

    internal static List<FileReplacementData> Clone(List<FileReplacementData>? replacements)
        => (replacements ?? []).Where(replacement => replacement != null).Select(replacement => new FileReplacementData
        {
            GamePaths = [.. replacement.GamePaths ?? []],
            Hash = replacement.Hash ?? string.Empty,
            FileSwapPath = replacement.FileSwapPath ?? string.Empty,
            Blake3 = replacement.Blake3 ?? string.Empty,
        }).ToList();

    private static NpcAction Clone(NpcAction action) => action switch
    {
        NpcEmoteAction a => new NpcEmoteAction { Enabled = a.Enabled, Emote = a.Emote, Loop = a.Loop, StayInPose = a.StayInPose, Duration = a.Duration },
        NpcMovementAction a => new NpcMovementAction { Enabled = a.Enabled, X = a.X, Y = a.Y, Z = a.Z, Speed = a.Speed, CustomSpeed = a.CustomSpeed },
        NpcPathAction a => new NpcPathAction
        {
            Enabled = a.Enabled,
            Points = (a.Points ?? []).Where(point => point != null).Select(point => new NpcPathPoint
            {
                X = point.X,
                Y = point.Y,
                Z = point.Z,
                Speed = point.Speed,
                CustomSpeed = point.CustomSpeed,
            }).ToList(),
        },
        NpcRotationAction a => new NpcRotationAction { Enabled = a.Enabled, TargetRotation = a.TargetRotation },
        NpcWaitAction a => new NpcWaitAction { Enabled = a.Enabled, Duration = a.Duration },
        NpcIdleAction a => new NpcIdleAction { Enabled = a.Enabled },
        NpcVisibilityAction a => new NpcVisibilityAction { Enabled = a.Enabled, Visible = a.Visible },
        NpcTimelineAction a => new NpcTimelineAction { Enabled = a.Enabled, TimelineIds = [.. a.TimelineIds ?? []], Duration = a.Duration },
        NpcSyncAction a => new NpcSyncAction { Enabled = a.Enabled },
        _ => throw new NotSupportedException(action.GetType().Name),
    };

    private static float YawOf(Quaternion rotation)
        => WrapAngle(2f * MathF.Atan2(rotation.Y, rotation.W));

    private static void Apply(HousingNpcEntry entry, Func<Vector3, Vector3> map, float yaw)
    {
        (entry.X, entry.Y, entry.Z) = Map(map, entry.X, entry.Y, entry.Z);
        entry.Rotation = WrapAngle(entry.Rotation + yaw);

        foreach (var waypoint in entry.Waypoints)
            (waypoint.X, waypoint.Y, waypoint.Z) = Map(map, waypoint.X, waypoint.Y, waypoint.Z);

        foreach (var action in entry.Actions)
        {
            switch (action)
            {
                case NpcMovementAction movement:
                    (movement.X, movement.Y, movement.Z) = Map(map, movement.X, movement.Y, movement.Z);
                    break;
                case NpcPathAction path:
                    foreach (var point in path.Points)
                        (point.X, point.Y, point.Z) = Map(map, point.X, point.Y, point.Z);
                    break;
                case NpcRotationAction rotation:
                    rotation.TargetRotation = WrapAngle(rotation.TargetRotation + yaw);
                    break;
            }
        }
    }

    private static (float X, float Y, float Z) Map(Func<Vector3, Vector3> map, float x, float y, float z)
    {
        var mapped = map(new Vector3(x, y, z));
        return (mapped.X, mapped.Y, mapped.Z);
    }
}
