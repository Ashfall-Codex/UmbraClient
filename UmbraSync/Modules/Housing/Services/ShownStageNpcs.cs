using System.Numerics;

namespace UmbraSync.Modules.Housing.Services;

public sealed record ShownStageNpcs(Guid ShareId, string OwnerUid, string StageName, StageShareManager.AppliedStageSource Source,
    byte[] Block, Vector3 Translation, Quaternion Rotation, float Scale)
{
    public IReadOnlyList<string> SwitchKeys { get; init; } = [];
}
