using UmbraSync.MareConfiguration.Configurations;

namespace UmbraSync.MareConfiguration;

public class ShareKeysConfigService(string configDir) : ConfigurationServiceBase<ShareKeysConfig>(configDir)
{
    public const string ConfigName = "sharekeys.json";

    public override string ConfigurationName => ConfigName;
}
