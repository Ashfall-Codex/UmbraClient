using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using UmbraSync.MareConfiguration.Configurations;
using UmbraSync.UI;

namespace UmbraSync.MareConfiguration;

public class ConfigurationMigrator(ILogger<ConfigurationMigrator> logger, UmbraConfigService mareConfig, SyncshellConfigService syncshellConfig) : IHostedService
{
    private readonly ILogger<ConfigurationMigrator> _logger = logger;
    private readonly UmbraConfigService _mareConfig = mareConfig;
    private readonly SyncshellConfigService _syncshellConfig = syncshellConfig;

    public void Migrate()
    {
        try
        {
            var path = _mareConfig.ConfigurationPath;
            if (!File.Exists(path)) return;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;

            bool changed = false;

            if (root.TryGetProperty("EnableAutoSyncDiscovery", out var enableAutoSync) &&
                _mareConfig.Current.EnableAutoDetectDiscovery != enableAutoSync.GetBoolean())
            {
                _mareConfig.Current.EnableAutoDetectDiscovery = enableAutoSync.GetBoolean();
                changed = true;
            }
            if (root.TryGetProperty("AllowAutoSyncPairRequests", out var allowAutoSync) &&
                _mareConfig.Current.AllowAutoDetectPairRequests != allowAutoSync.GetBoolean())
            {
                _mareConfig.Current.AllowAutoDetectPairRequests = allowAutoSync.GetBoolean();
                changed = true;
            }
            if (root.TryGetProperty("AutoSyncMaxDistanceMeters", out var maxDistSync) &&
                maxDistSync.TryGetInt32(out var md) &&
                _mareConfig.Current.AutoDetectMaxDistanceMeters != md)
            {
                _mareConfig.Current.AutoDetectMaxDistanceMeters = md;
                changed = true;
            }
            if (root.TryGetProperty("AutoSyncMuteMinutes", out var muteSync) &&
                muteSync.TryGetInt32(out var mm) &&
                _mareConfig.Current.AutoDetectDeclineCooldownMinutes != mm)
            {
                _mareConfig.Current.AutoDetectDeclineCooldownMinutes = mm;
                changed = true;
            }

            // Migration : ChatTargetSoundEnabled → ChatTargetSoundMasterEnabled
            if (!_mareConfig.Current.ChatTargetSoundMasterEnabled
                && (_mareConfig.Current.ChatTargetSoundEnabled || _mareConfig.Current.ChatTargetSoundReverseEnabled))
            {
                _mareConfig.Current.ChatTargetSoundMasterEnabled = true;
                changed = true;
            }

            // Migration : EnableParallelPairProcessing supprimé. Si l'utilisateur l'avait passé
            // à false explicitement, on préserve l'intention en forçant MaxConcurrentPairApplications=1.
            if (root.TryGetProperty("EnableParallelPairProcessing", out var enableParallel)
                && enableParallel.ValueKind == JsonValueKind.False
                && _mareConfig.Current.MaxConcurrentPairApplications > 1)
            {
                _mareConfig.Current.MaxConcurrentPairApplications = 1;
                changed = true;
            }
            
            if (!root.TryGetProperty("UiGlass", out _))
            {
                var config = _mareConfig.Current;
                if (config.UiReduceTransparency)
                    config.UiGlass = 1f;
                else if (root.TryGetProperty("UiOpacity", out _) && Math.Abs(config.UiOpacity - 0.88f) > 0.001f)
                    config.UiGlass = UiSharedService.GlassFromOpacity(config.UiOpacity);
                else
                    config.UiGlass = UmbraConfig.DefaultGlass;
                config.UiReduceTransparency = false;
                changed = true;
            }

            if (changed)
            {
                _logger.LogInformation("Migrated config");
                _mareConfig.Save();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Configuration migration failed");
        }

        MigrateSyncshellConfig();
    }

    private void MigrateSyncshellConfig()
    {
        try
        {
            var path = _syncshellConfig.ConfigurationPath;
            if (!File.Exists(path)) return;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("GroupCollectionOverrides", out _)
                || doc.RootElement.TryGetProperty("EnableCollectionOverrides", out _))
            {
                _logger.LogInformation("Removed syncshell collection overrides from config");
                _syncshellConfig.Save();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Syncshell configuration migration failed");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Migrate();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}