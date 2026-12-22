namespace UmbraSync.Services.CharaData.Models;

public sealed record HandledCharaDataEntry(string Name, bool IsSelf, Guid? CustomizePlus, CharaDataMetaInfoExtendedDto MetaInfo)
{
    public float? OriginalHeight { get; init; }
    public CharaDataMetaInfoExtendedDto MetaInfo { get; set; } = MetaInfo;
}