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
    private readonly HousingVisitScope _visit = new();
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

        _mediator.Subscribe<HousingPlotEnteredMessage>(this, OnHousingPlotEntered);
        _mediator.Subscribe<HousingPlotSettledMessage>(this, OnHousingPlotSettled);
        _mediator.Subscribe<HousingPlotLeftMessage>(this, _ => OnHousingPlotLeft());
        _mediator.Subscribe<ZoneSwitchStartMessage>(this, _ =>
        {
            _visit.Cancel();
            _manager.InvalidateApplied("changement de zone");
        });
        _mediator.Subscribe<HousingNpcSharedScenePurgedMessage>(this, _ => OnSharedScenePurged());
        _mediator.Subscribe<ConnectedMessage>(this, _ => OnConnected());
        _mediator.Subscribe<HousingNpcShareTestMessage>(this, _ => OnShareTest());
        _mediator.Subscribe<HousingScenarioSyncPreferenceChangedMessage>(this, _ => OnPreferenceChanged());

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping HousingScenarioSyncService");
        _visit.Stop();
        _mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private void OnHousingPlotEntered(HousingPlotEnteredMessage msg)
    {
        _logger.LogDebug("Scenario sync : entered housing plot {Server}:{Territory}:{Ward}:{House}",
            msg.LocationInfo.ServerId, msg.LocationInfo.TerritoryId, msg.LocationInfo.WardId, msg.LocationInfo.HouseId);

        _currentPlotLocation = msg.LocationInfo;
        var token = _visit.Renew();
        if (_dalamudUtil.IsZoning) _ = PrepareScenarioAsync(msg.LocationInfo, token);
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
    private void OnHousingPlotSettled(HousingPlotSettledMessage msg)
    {
        if (_currentPlotLocation != msg.LocationInfo || _dalamudUtil.IsZoning)
        {
            _logger.LogDebug("Scenario sync : plot settled ignoré, localisation changée entre-temps");
            return;
        }

        _ = TryApplyScenarioAsync(msg.LocationInfo);
    }

    private void OnHousingPlotLeft()
    {
        _logger.LogDebug("Scenario sync : left housing plot");
        _currentPlotLocation = null;
        _visit.Cancel();
        _manager.ScheduleDelayedCleanup();
    }
    
    private void OnPreferenceChanged()
    {
        var location = _currentPlotLocation;
        if (location == null) return;

        _ = TryApplyScenarioAsync(location.Value);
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
            _logger.LogDebug("Scenario sync : connected (hors housing, rien à faire)");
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
                if (current == null) return; // housing quitté pendant le jitter
                await _manager.CheckAndApplyForLocationAsync(current.Value, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Scenario sync au connect annulé : logement quitté");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scenario sync au connect échoué");
            }
        });
    }

    private async Task TryApplyScenarioAsync(LocationInfo location)
    {
        try
        {
            await _manager.CheckAndApplyForLocationAsync(location, _visit.EnsureActive()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Échec apply scénario pour location {Server}:{Territory}:{Ward}:{House}",
                location.ServerId, location.TerritoryId, location.WardId, location.HouseId);
        }
    }
}
