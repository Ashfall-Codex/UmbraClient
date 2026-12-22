using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.MareConfiguration;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingFurnitureSyncService : IHostedService, IMediatorSubscriber
{
    private readonly ILogger<HousingFurnitureSyncService> _logger;
    private readonly MareMediator _mediator;
    private readonly HousingShareManager _housingShareManager;
    private readonly UmbraConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly HousingVisitScope _visit = new();
    private LocationInfo? _currentPlotLocation;

    public HousingFurnitureSyncService(
        ILogger<HousingFurnitureSyncService> logger,
        MareMediator mediator,
        HousingShareManager housingShareManager,
        UmbraConfigService configService,
        DalamudUtilService dalamudUtil)
    {
        _logger = logger;
        _mediator = mediator;
        _housingShareManager = housingShareManager;
        _configService = configService;
        _dalamudUtil = dalamudUtil;
    }

    public MareMediator Mediator => _mediator;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting HousingFurnitureSyncService");

        // Nettoyer les mods housing orphelins de sessions précédentes
        _housingShareManager.CleanupStaleMods();

        _mediator.Subscribe<HousingPlotEnteredMessage>(this, OnHousingPlotEntered);
        _mediator.Subscribe<HousingPlotSettledMessage>(this, OnHousingPlotSettled);
        _mediator.Subscribe<HousingPlotLeftMessage>(this, _ => OnHousingPlotLeft());
        _mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => _visit.Cancel());
        _mediator.Subscribe<ApplyDefaultsToAllSyncsMessage>(this, OnDefaultsChanged);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping HousingFurnitureSyncService");
        _visit.Stop();
        _mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private void OnHousingPlotEntered(HousingPlotEnteredMessage msg)
    {
        _currentPlotLocation = msg.LocationInfo;
        var token = _visit.Renew();
        if (_dalamudUtil.IsZoning) _ = PrepareHousingModsAsync(msg.LocationInfo, token);
    }

    private async Task PrepareHousingModsAsync(LocationInfo location, CancellationToken token)
    {
        try
        {
            await _housingShareManager.PrepareForLocationAsync(location, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Préparation des meubles à l'entrée échouée");
        }
    }

    private void OnHousingPlotSettled(HousingPlotSettledMessage msg)
    {
        _logger.LogDebug("Settled in housing plot {Server}:{Territory}:{Ward}:{House}",
            msg.LocationInfo.ServerId, msg.LocationInfo.TerritoryId, msg.LocationInfo.WardId, msg.LocationInfo.HouseId);

        if (_currentPlotLocation != msg.LocationInfo || _dalamudUtil.IsZoning)
        {
            _logger.LogDebug("Meubles : stabilisation ignorée, localisation changée entre-temps");
            return;
        }

        //Global : si la synchro housing est désactivée, ne pas appliquer
        if (_configService.Current.DefaultDisableHousingMods)
        {
            _logger.LogInformation("Synchro housing globalement désactivée, skip");
            _visit.Cancel();
            return;
        }

        _ = TryApplyHousingModsAsync(msg.LocationInfo);
    }

    private void OnDefaultsChanged(ApplyDefaultsToAllSyncsMessage msg)
    {
        // Réagir quand housing est désactivé alors qu'un mod est déjà appliqué
        if (!_configService.Current.DefaultDisableHousingMods) return;

        _visit.Cancel();
        if (!_housingShareManager.IsApplied) return;

        _logger.LogInformation("Housing désactivé globalement, suppression du mod appliqué");
        _ = RemoveAndRedrawAsync();
    }

    private async Task RemoveAndRedrawAsync()
    {
        try
        {
            await _housingShareManager.RemoveAppliedModsAsync().ConfigureAwait(false);
            await _housingShareManager.RedrawPreviouslyModdedFurnitureAsync().ConfigureAwait(false);
            _logger.LogInformation("Meubles du partage rechargés après désactivation du housing");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Échec du redraw furniture après désactivation housing");
        }
    }

    private void OnHousingPlotLeft()
    {
        _logger.LogDebug("Left housing plot");
        _currentPlotLocation = null;
        _visit.Cancel();
        _housingShareManager.ScheduleDelayedCleanup();
    }

    private async Task TryApplyHousingModsAsync(LocationInfo location)
    {
        try
        {
            await _housingShareManager.CheckAndApplyForLocationAsync(location, _visit.EnsureActive()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply housing mods for location {Server}:{Territory}:{Ward}:{House}",
                location.ServerId, location.TerritoryId, location.WardId, location.HouseId);
        }
    }
}
