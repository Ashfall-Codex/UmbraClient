using System.Runtime.InteropServices;

namespace UmbraSync.Modules.Housing.Services;

public enum NpcGroupKind
{
    HousingLocal,
    HousingShared,
    DecorPreview,
    Decor,
}

[StructLayout(LayoutKind.Auto)]
public readonly record struct NpcGroupKey(NpcGroupKind Kind, string Id)
{
    public static NpcGroupKey HousingLocal { get; } = new(NpcGroupKind.HousingLocal, string.Empty);
    public static NpcGroupKey HousingShared { get; } = new(NpcGroupKind.HousingShared, string.Empty);

    public static NpcGroupKey ForPreview(string sceneId) => new(NpcGroupKind.DecorPreview, sceneId);
    public static NpcGroupKey ForDecor(Guid shareId) => new(NpcGroupKind.Decor, shareId.ToString("N"));

    public bool IsHousing => Kind is NpcGroupKind.HousingLocal or NpcGroupKind.HousingShared;
}
