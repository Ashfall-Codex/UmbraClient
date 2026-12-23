using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Services;

public class HousingMonitorService : IHostedService, IMediatorSubscriber
{
    private readonly ILogger<HousingMonitorService> _logger;
    private readonly MareMediator _mediator;
    private readonly DalamudUtilService _dalamudUtil;
    private const int PlotSettleDelayMs = 3000;
    private const int LoggedOutRetryDelayMs = 5000;
    private const int ZoningRetryDelayMs = 500;
    private LocationInfo _lastLocation = new();
    private long _lastAwayTick;
    private readonly PlaceTracker _plot = new(PlotSettleDelayMs);
    private readonly PlaceTracker _outdoorArea = new(PlotSettleDelayMs);
    private CancellationTokenSource? _loopCts;

    public HousingMonitorService(ILogger<HousingMonitorService> logger, MareMediator mediator, DalamudUtilService dalamudUtil)
    {
        _logger = logger;
        _mediator = mediator;
        _dalamudUtil = dalamudUtil;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting HousingMonitorService");
        _loopCts = new CancellationTokenSource();
        _ = Task.Run(() => Loop(_loopCts.Token), _loopCts.Token);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping HousingMonitorService");
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_dalamudUtil.IsFrameworkUnloading) return;

            try
            {
                var currentLocation = await _dalamudUtil.GetMapDataAsync().ConfigureAwait(false);
                if (currentLocation.ServerId == 0)
                {
                    _plot.Reload(Environment.TickCount64);
                    if (_dalamudUtil.IsLoggedIn) _outdoorArea.Reload(Environment.TickCount64);
                    else LeaveOutdoorArea(null);
                    await Task.Delay(_lastLocation.ServerId == 0 ? LoggedOutRetryDelayMs : ZoningRetryDelayMs, ct).ConfigureAwait(false);
                    continue;
                }
                var area = _dalamudUtil.IsInDuty ? null : OutdoorAreas.Normalize(currentLocation);
                LeaveOutdoorArea(area);
                if (_dalamudUtil.IsZoning || HasReloaded())
                {
                    _plot.Reload(Environment.TickCount64);
                    _outdoorArea.Reload(Environment.TickCount64);
                }

                // Détecter les changements de plot AVANT l'update de position,
                // pour que _currentPlot soit positionné dans SlotService avant que
                // OnHousingPositionUpdate ne lance son appel async SlotGetNearby.
                bool hasChanged = currentLocation.ServerId != _lastLocation.ServerId ||
                                 currentLocation.TerritoryId != _lastLocation.TerritoryId ||
                                 currentLocation.WardId != _lastLocation.WardId ||
                                 currentLocation.HouseId != _lastLocation.HouseId ||
                                 currentLocation.DivisionId != _lastLocation.DivisionId ||
                                 currentLocation.RoomId != _lastLocation.RoomId;

                if (hasChanged)
                {
                    _logger.LogDebug("Location changed from {lastServer}:{lastTerritory}:{lastWard}:{lastHouse}:{lastDivision}:{lastRoom} to {currentServer}:{currentTerritory}:{currentWard}:{currentHouse}:{currentDivision}:{currentRoom}",
                        _lastLocation.ServerId, _lastLocation.TerritoryId, _lastLocation.WardId, _lastLocation.HouseId, _lastLocation.DivisionId, _lastLocation.RoomId,
                        currentLocation.ServerId, currentLocation.TerritoryId, currentLocation.WardId, currentLocation.HouseId, currentLocation.DivisionId, currentLocation.RoomId);

                    bool wasInHousing = _lastLocation.HouseId != 0;
                    bool isInHousing = currentLocation.HouseId != 0;
                    
                    if (wasInHousing && isInHousing)
                    {
                        _mediator.Publish(new HousingPlotLeftMessage());
                    }

                    if (isInHousing)
                    {
                        _mediator.Publish(new HousingPlotEnteredMessage(currentLocation));
                        _plot.Leave(null);
                        _plot.Enter(currentLocation, Environment.TickCount64);
                    }
                    else if (wasInHousing)
                    {
                        _mediator.Publish(new HousingPlotLeftMessage());
                        _plot.Leave(null);
                    }

                    _lastLocation = currentLocation;
                }
                else if (_plot.Settle(Environment.TickCount64, IsStillLoading))
                {
                    _logger.LogDebug("Housing plot settled after {DelayMs}ms", PlotSettleDelayMs);
                    _mediator.Publish(new HousingPlotSettledMessage(_lastLocation));
                }

                ReachOutdoorArea(area);

                var playerTransform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
                if (playerTransform != null)
                {
                    _mediator.Publish(new HousingPositionUpdateMessage(currentLocation.ServerId, currentLocation.TerritoryId, currentLocation.DivisionId, currentLocation.WardId, playerTransform.Value.Position));
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (_dalamudUtil.IsFrameworkUnloading) return;
                _logger.LogError(ex, "Error in HousingMonitorService Loop");
            }

            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
    }

    private bool IsStillLoading => _dalamudUtil.IsZoning || _dalamudUtil.LastFrameTick <= _dalamudUtil.LastAwayTick;

    private bool HasReloaded()
    {
        long awayTick = _dalamudUtil.LastAwayTick;
        if (awayTick == _lastAwayTick) return false;
        _lastAwayTick = awayTick;
        return true;
    }

    private void LeaveOutdoorArea(LocationInfo? area)
    {
        if (!_outdoorArea.Leave(area)) return;
        _logger.LogDebug("Outdoor area left");
        _mediator.Publish(new OutdoorAreaLeftMessage());
    }

    private void ReachOutdoorArea(LocationInfo? area)
    {
        if (area is not { } here) return;
        if (_outdoorArea.Enter(here, Environment.TickCount64))
        {
            _logger.LogDebug("Outdoor area entered {server}:{territory}:{ward}:{division}", here.ServerId, here.TerritoryId, here.WardId, here.DivisionId);
            _mediator.Publish(new OutdoorAreaEnteredMessage(here));
        }
        else if (_outdoorArea.Settle(Environment.TickCount64, IsStillLoading))
        {
            _logger.LogDebug("Outdoor area settled after {DelayMs}ms", PlotSettleDelayMs);
            _mediator.Publish(new OutdoorAreaSettledMessage(here));
        }
    }

    public MareMediator Mediator => _mediator;
}