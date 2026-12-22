namespace UmbraSync.MareConfiguration.Configurations;

[Serializable]
public class ShareKeysConfig : IMareConfiguration
{
    public Dictionary<string, List<string>> Identities { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> KnownPublicKeys { get; set; } = new(StringComparer.Ordinal);
    public List<string> TrustedSyncshells { get; set; } = [];
    public int Version { get; set; } = 0;
}
