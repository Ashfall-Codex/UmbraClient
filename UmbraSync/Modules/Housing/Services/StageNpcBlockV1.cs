using MessagePack;

namespace UmbraSync.Modules.Housing.Services;

[MessagePackObject]
public class StageNpcBlockV1
{
    [Key(0)] public int FormatVersion { get; set; } = 1;
    [Key(1)] public List<string> Entries { get; set; } = [];
    [Key(2)] public long ModBytes { get; set; }
    [Key(3)] public int TerritoryId { get; set; }
}
