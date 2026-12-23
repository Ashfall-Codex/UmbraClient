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
    private const int PlacesChangedDelayMs = 500;
    private readonly HousingVisitScope _visit = new();
    private readonly HousingVisitScope _placesChange = new();
    private readonly SharedListReader _reader = new();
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

        _mediator.Subscribe<HousingPlotEnteredMessage>(this, msg => OnPlaceEntered(msg.LocationInfo));
        _mediator.Subscribe<HousingPlotSettledMessage>(this, msg => OnPlaceSettled(msg.LocationInfo));
        _mediator.Subscribe<HousingPlotLeftMessage>(this, _ => OnPlaceLeft());
        _mediator.Subscribe<OutdoorAreaEnteredMessage>(this, msg =>
        {
            if (OutdoorAreas.IsResidential(msg.LocationInfo)) OnPlaceEntered(msg.LocationInfo);
        });
        _mediator.Subscribe<OutdoorAreaSettledMessage>(this, msg =>
        {
            if (OutdoorAreas.IsResidential(msg.LocationInfo)) OnPlaceSettled(msg.LocationInfo);
        });
        _mediator.Subscribe<OutdoorAreaLeftMessage>(this, _ =>
        {
            if (_currentPlotLocation != null) OnPlaceLeft();
        });
        _mediator.Subscribe<ConnectedMessage>(this, _ => OnConnected());
        _mediator.Subscribe<ZoneSwitchStartMessage>(this, _ =>
        {
            _visit.Cancel();
            _housingShareManager.LeaveLocation();
        });
        _mediator.Subscribe<ApplyDefaultsToAllSyncsMessage>(this, OnDefaultsChanged);
        _mediator.Subscribe<PlacesChangedMessage>(this, _ => OnPlacesChanged());
        _mediator.Subscribe<HousingFurnitureRecheckMessage>(this, _ => Recheck());
        _mediator.Subscribe<ShareUnsettledMessage>(this, msg =>
        {
            if (msg.Element == PlaceElement.Furniture && _currentPlotLocation is { } location) _ = TryApplyHousingModsAsync(location, hasFailed: true);
        });

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping HousingFurnitureSyncService");
        _visit.Stop();
        _placesChange.Stop();
        _reader.Stop();
        _housingShareManager.LeaveLocation();
        _mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private void OnPlaceEntered(LocationInfo location)
    {
        _currentPlotLocation = location;
        var token = _visit.Renew();
        _housingShareManager.KeepAppliedAt(location);
        if (_dalamudUtil.IsZoning) _ = PrepareHousingModsAsync(location, token);
    }

    private void OnConnected()
    {
        if (_currentPlotLocation is not { } location) return;
        _ = ApplyAfterConnectionAsync(location, _visit.EnsureActive());
    }

    private async Task ApplyAfterConnectionAsync(LocationInfo location, CancellationToken token)
    {
        try
        {
            await Task.Delay(Random.Shared.Next(2000, 8000), token).ConfigureAwait(false);
            if (_currentPlotLocation != location || _dalamudUtil.IsZoning || _configService.Current.DefaultDisableHousingMods) return;
            await CheckAsync(location, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Meubles à la connexion : quartier quitté ou lecture plus récente");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Vérification des meubles à la connexion en échec");
        }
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

    private void OnPlaceSettled(LocationInfo location)
    {
        _logger.LogDebug("Settled in {Server}:{Territory}:{Ward}:{House}",
            location.ServerId, location.TerritoryId, location.WardId, location.HouseId);

        if (_currentPlotLocation != location || _dalamudUtil.IsZoning)
        {
            _logger.LogDebug("Meubles : stabilisation ignorée, localisation changée entre-temps");
            return;
        }

        //Global : si la synchro housing est désactivée, ne pas appliquer
        if (_configService.Current.DefaultDisableHousingMods)
        {
            _logger.LogInformation("Synchro housing globalement désactivée, skip");
            _visit.Cancel();
            _housingShareManager.LeaveLocation();
            return;
        }

        _ = TryApplyHousingModsAsync(location);
    }

    private void OnPlacesChanged()
    {
        if (!_configService.Current.DefaultDisableHousingMods) Recheck();
    }

    private void Recheck()
    {
        if (_currentPlotLocation is { } location) _ = RecheckAsync(location, _placesChange.Renew());
    }

    private async Task RecheckAsync(LocationInfo location, CancellationToken token)
    {
        try
        {
            await Task.Delay(PlacesChangedDelayMs, token).ConfigureAwait(false);
            var visit = _visit.EnsureActive();
            if (_currentPlotLocation != location || _dalamudUtil.IsZoning) return;
            _housingShareManager.ForgetPreparedShares();
            await CheckAsync(location, visit).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogTrace("Vérification des meubles regroupée");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Vérification des meubles en échec");
        }
    }

    private void OnDefaultsChanged(ApplyDefaultsToAllSyncsMessage msg)
    {
        // Réagir quand housing est désactivé alors qu'un mod est déjà appliqué
        if (!_configService.Current.DefaultDisableHousingMods) return;

        _visit.Cancel();
        _housingShareManager.LeaveLocation();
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

    private void OnPlaceLeft()
    {
        _logger.LogDebug("Place left");
        _currentPlotLocation = null;
        _placesChange.Cancel();
        _visit.Cancel();
        _housingShareManager.LeaveLocation();
        _housingShareManager.ScheduleDelayedCleanup();
    }

    private Task CheckAsync(LocationInfo location, CancellationToken token, bool hasFailed = false)
        => _reader.ReadAsync(() => _housingShareManager.CheckAndApplyForLocationAsync(location, token),
            () => _currentPlotLocation == location && !_dalamudUtil.IsZoning && !_configService.Current.DefaultDisableHousingMods, token, hasFailed);

    private async Task TryApplyHousingModsAsync(LocationInfo location, bool hasFailed = false)
    {
        try
        {
            await CheckAsync(location, _visit.EnsureActive(), hasFailed).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Meubles : lieu quitté ou lecture plus récente");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply housing mods for location {Server}:{Territory}:{Ward}:{House}",
                location.ServerId, location.TerritoryId, location.WardId, location.HouseId);
        }
    }
}
