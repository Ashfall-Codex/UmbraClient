using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;

/// <summary>
/// Orchestrateur du sync des scénarios NPC
/// </summary>
public sealed class HousingScenarioSyncService : IHostedService, IMediatorSubscriber
{
    private readonly ILogger<HousingScenarioSyncService> _logger;
    private readonly MareMediator _mediator;
    private readonly HousingScenarioManager _manager;
    private readonly DalamudUtilService _dalamudUtil;
    private const int PlacesChangedDelayMs = 500;
    private readonly HousingVisitScope _visit = new();
    private readonly HousingVisitScope _placesChange = new();
    private readonly SharedListReader _reader = new();
    private LocationInfo? _currentPlotLocation;

    public HousingScenarioSyncService(
        ILogger<HousingScenarioSyncService> logger,
        MareMediator mediator,
        HousingScenarioManager manager,
        DalamudUtilService dalamudUtil)
    {
        _logger = logger;
        _mediator = mediator;
        _manager = manager;
        _dalamudUtil = dalamudUtil;
    }

    public MareMediator Mediator => _mediator;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting HousingScenarioSyncService");

        // Plus de nettoyage crash-safe nécessaire : les scènes partagées sont spawnées en mémoire
        // (aucun fichier écrit sur disque), elles disparaissent donc d'elles-mêmes au redémarrage.

        _mediator.Subscribe<HousingPlotEnteredMessage>(this, msg => OnPlaceEntered(msg.LocationInfo));
        _mediator.Subscribe<HousingPlotSettledMessage>(this, msg => OnPlaceSettled(msg.LocationInfo));
        _mediator.Subscribe<HousingPlotLeftMessage>(this, _ => OnPlaceLeft());
        _mediator.Subscribe<OutdoorAreaEnteredMessage>(this, msg => OnPlaceEntered(msg.LocationInfo));
        _mediator.Subscribe<OutdoorAreaSettledMessage>(this, msg => OnPlaceSettled(msg.LocationInfo));
        _mediator.Subscribe<OutdoorAreaLeftMessage>(this, _ => OnPlaceLeft());
        _mediator.Subscribe<ZoneSwitchStartMessage>(this, _ =>
        {
            _visit.Cancel();
            _manager.LeaveLocation();
            _manager.InvalidateApplied("changement de zone");
        });
        _mediator.Subscribe<HousingNpcSharedScenePurgedMessage>(this, _ => OnSharedScenePurged());
        _mediator.Subscribe<ConnectedMessage>(this, _ => OnConnected());
        _mediator.Subscribe<StageEditSessionMessage>(this, msg => _manager.UpdateSession(msg.Session));
        _mediator.Subscribe<HousingNpcShareTestMessage>(this, _ => OnShareTest());
        _mediator.Subscribe<HousingScenarioSyncPreferenceChangedMessage>(this, _ => OnPreferenceChanged());
        _mediator.Subscribe<PlacesChangedMessage>(this, msg =>
        {
            if (_currentPlotLocation is { } location && _manager.CanShowOwnAt(location)) _ = RecheckAsync(location, _placesChange.Renew());
        });
        _mediator.Subscribe<ShareUnsettledMessage>(this, msg =>
        {
            if (msg.Element == PlaceElement.Npc && _currentPlotLocation is { } location) _ = TryApplyScenarioAsync(location, hasFailed: true);
        });

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping HousingScenarioSyncService");
        _visit.Stop();
        _placesChange.Stop();
        _reader.Stop();
        _manager.LeaveLocation();
        _mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private void OnPlaceEntered(LocationInfo location)
    {
        _logger.LogDebug("Scenario sync : entered {Server}:{Territory}:{Ward}:{House}",
            location.ServerId, location.TerritoryId, location.WardId, location.HouseId);

        _currentPlotLocation = location;
        var token = _visit.Renew();
        if (_dalamudUtil.IsZoning) _ = PrepareScenarioAsync(location, token);
    }

    private async Task PrepareScenarioAsync(LocationInfo location, CancellationToken token)
    {
        try
        {
            await _manager.PrepareForLocationAsync(location, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Préparation du scénario à l'entrée échouée");
        }
    }

    // La recherche du scénario attend le message « stabilisé » (3 s après l'entrée) : juste après
    // un changement de zone, Penumbra/Glamourer ne sont pas prêts et les PNJ sortent en vanilla
    // ou avec l'apparence du joueur.
    private void OnPlaceSettled(LocationInfo location)
    {
        if (_currentPlotLocation != location || _dalamudUtil.IsZoning)
        {
            _logger.LogDebug("Scenario sync : settled ignoré, localisation changée entre-temps");
            return;
        }

        _ = TryApplyScenarioAsync(location);
    }

    private void OnPlaceLeft()
    {
        _logger.LogDebug("Scenario sync : place left");
        _currentPlotLocation = null;
        _visit.Cancel();
        _manager.LeaveLocation();
        _manager.ScheduleDelayedCleanup();
    }

    private void OnPreferenceChanged()
    {
        var location = _currentPlotLocation;
        if (location == null) return;

        _ = TryApplyScenarioAsync(location.Value);
    }

    private async Task RecheckAsync(LocationInfo location, CancellationToken token)
    {
        try
        {
            await Task.Delay(PlacesChangedDelayMs, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_currentPlotLocation == location && !_dalamudUtil.IsZoning) await TryApplyScenarioAsync(location).ConfigureAwait(false);
    }

    private void OnSharedScenePurged()
    {
        _manager.InvalidateApplied("PNJ partagés retirés de l'écran");
        
    }

    private void OnShareTest()
    {
        _logger.LogInformation("npcsharetest : commande reçue");
        _ = Task.Run(async () =>
        {
            try
            {
                await _manager.ForceApplyOwnShareAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "npcsharetest échoué");
            }
        });
    }

    private void OnConnected()
    {
        var location = _currentPlotLocation;
        if (location == null)
        {
            _logger.LogDebug("Scenario sync : connected (aucun lieu connu, rien à faire)");
            return;
        }

        // Anti-burst (règle post-mortem 2026-05-05) : jitter 2-8s avant le premier RPC pour
        // étaler le burst de requêtes des services abonnés à ConnectedMessage au lieu de tout
        // concentrer sur la première seconde de la connexion.
        var token = _visit.EnsureActive();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Random.Shared.Next(2000, 8000), token).ConfigureAwait(false);
                var current = _currentPlotLocation;
                if (current == null) return;
                await CheckAsync(current.Value, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Scenario sync au connect annulé : lieu quitté");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scenario sync au connect échoué");
            }
        });
    }

    private Task CheckAsync(LocationInfo location, CancellationToken token, bool hasFailed = false)
        => _reader.ReadAsync(() => _manager.CheckAndApplyForLocationAsync(location, token),
            () => _currentPlotLocation == location && !_dalamudUtil.IsZoning, token, hasFailed);

    private async Task TryApplyScenarioAsync(LocationInfo location, bool hasFailed = false)
    {
        try
        {
            await CheckAsync(location, _visit.EnsureActive(), hasFailed).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Scenario sync : lieu quitté ou lecture plus récente");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Échec apply scénario pour location {Server}:{Territory}:{Ward}:{House}",
                location.ServerId, location.TerritoryId, location.WardId, location.HouseId);
        }
    }
}
