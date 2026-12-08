using UmbraSync.MareConfiguration.Configurations;

namespace UmbraSync.MareConfiguration;

public class UmbraConfigService : ConfigurationServiceBase<UmbraConfig>
{
    public const string ConfigName = "config.json";

    public UmbraConfigService(string configDir) : base(configDir)
    {
    }

    public override string ConfigurationName => ConfigName;
}