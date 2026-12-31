using System.Runtime.InteropServices;

namespace UmbraSync.Modules.Housing.Services;

public enum DecorNpcStatus
{
    None,
    Loading,
    Shown,
    Partial,
    Hidden,
    Disabled,
    InDuty,
    OutOfReach,
    LimitReached,
    Failed,
    TooLarge,
}

public sealed record DecorNpcState(Guid ShareId, DecorNpcStatus Status, int Expected, int Placed, int MissingFiles, long ModBytes)
{
    public static DecorNpcState None { get; } = new(Guid.Empty, DecorNpcStatus.None, 0, 0, 0, 0);

    public bool Previewed { get; init; }
    public bool HasNpcs => Status != DecorNpcStatus.None && (Previewed || Status != DecorNpcStatus.Shown || Expected > 0);
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct DecorPlace(uint TerritoryId, uint InteriorTerritoryId);

[StructLayout(LayoutKind.Auto)]
public readonly record struct DecorNpcInputs
{
    public bool HasNpcs { get; init; }
    public bool Readable { get; init; }
    public bool Previewed { get; init; }
    public bool Disabled { get; init; }
    public bool Hidden { get; init; }
    public bool InDuty { get; init; }
    public bool OutOfReach { get; init; }
}

public static class DecorNpcPolicy
{
    public const int SettleDelayMs = 3000;
    public const int RepairDelayMs = 10_000;

    public static DecorNpcStatus Decide(in DecorNpcInputs inputs)
    {
        if (!inputs.HasNpcs) return DecorNpcStatus.None;
        if (inputs.Previewed) return DecorNpcStatus.Shown;
        if (inputs.Disabled) return DecorNpcStatus.Disabled;
        if (inputs.Hidden) return DecorNpcStatus.Hidden;
        if (!inputs.Readable) return DecorNpcStatus.Failed;
        if (inputs.InDuty) return DecorNpcStatus.InDuty;
        return inputs.OutOfReach ? DecorNpcStatus.OutOfReach : DecorNpcStatus.Loading;
    }

    public static DecorNpcStatus AfterPlacement(int expected, int placed, int missingFiles, bool hasRoom)
    {
        if (expected == 0) return DecorNpcStatus.Shown;
        if (placed <= 0) return hasRoom ? DecorNpcStatus.Failed : DecorNpcStatus.LimitReached;
        return placed < expected || missingFiles > 0 ? DecorNpcStatus.Partial : DecorNpcStatus.Shown;
    }

    public static bool IsDisabled(bool scenariosOffByDefault, bool? scenariosOffForAuthor,
        bool fromCatalog, bool stagesOffByDefault, bool? stagesOffForAuthor)
        => scenariosOffByDefault
            || scenariosOffForAuthor == true
            || (fromCatalog && (stagesOffForAuthor ?? stagesOffByDefault));

    public static bool IsSamePlace(HousingNpcScenario scene, DecorPlace place)
        => scene.TerritoryId != 0
            && scene.TerritoryId == place.TerritoryId
            && scene.InteriorTerritoryId == place.InteriorTerritoryId;

    public static bool CanPublishAt(HousingNpcScenario scene, uint territoryId, bool indoor)
        => scene.TerritoryId != 0
            && scene.TerritoryId == territoryId
            && (scene.InteriorTerritoryId != 0) == indoor;

    public static bool IsPreviewWanted(HousingNpcScenario scene, DecorPlace? place, bool inDuty, bool editing, bool decorVisible)
        => scene.Entries.Count > 0
            && !inDuty
            && (editing || decorVisible)
            && place is { } here
            && IsSamePlace(scene, here);

    public static bool IsSettled(long nowMs, long lastTransitionMs)
        => nowMs - lastTransitionMs >= SettleDelayMs;

    public static bool CanRepair(long nowMs, long startedAtMs, long lastAwayMs)
        => lastAwayMs >= startedAtMs || nowMs - startedAtMs >= RepairDelayMs;
}
