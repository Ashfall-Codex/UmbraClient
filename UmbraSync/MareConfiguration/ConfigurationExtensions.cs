using UmbraSync.MareConfiguration.Configurations;

namespace UmbraSync.MareConfiguration;

public static class ConfigurationExtensions
{
    public static bool HasValidSetup(this UmbraConfig configuration)
    {
        return configuration.AcceptedAgreement && configuration.InitialScanComplete
                    && !string.IsNullOrEmpty(configuration.CacheFolder)
                    && Directory.Exists(configuration.CacheFolder);
    }

    public static bool HasValidRgpdConsent(this UmbraConfig configuration)
    {
        return configuration.RgpdConsentGiven
            && configuration.AcceptedRgpdVersion >= UmbraConfig.ExpectedRgpdVersion;
    }
}