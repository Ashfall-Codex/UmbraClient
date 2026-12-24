using UmbraSync.MareConfiguration.Models;

namespace UmbraSync.MareConfiguration.Configurations;

[Serializable]
public class NotificationsConfig : IMareConfiguration
{
    public List<StoredNotification> Notifications { get; set; } = new();
    public Dictionary<string, List<Guid>> AnnouncedShares { get; set; } = new(StringComparer.Ordinal);
    public int Version { get; set; } = 1;
}