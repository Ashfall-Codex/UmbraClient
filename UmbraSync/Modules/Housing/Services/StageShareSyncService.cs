using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;

public sealed class StageShareSyncService : IHostedService, IMediatorSubscriber
{
    private const int LocationDebounceMs = 1500;
    private const int OwnDecorsDebounceMs = 500;
    private const int OwnDecorsRetryMs = 15000;
    private const int OwnDecorsMaxRetries = 5;

    private readonly ILogger<StageShareSyncService> _logger;
    private readonly MareMediator _mediator;
    private readonly StageShareManager _manager;
    private readonly PlaceManager _places;
    private readonly SharedListReader _reader = new();
    private CancellationTokenSource? _debounceCts;
    private StageLocationDto? _currentLocation;
    private int _refreshesInFlight;
    private int _localStagesVersion;
    private readonly HousingVisitScope _ownDecors = new();
    private readonly HousingVisitScope _lifetime = new();
    private OwnDecorsState? _ownDecorsState;
    private int _ownDecorsRetries;
    private long _ownDecorsRetryAt = long.MaxValue;

    private sealed record OwnDecorsState(IReadOnlyList<PlaceEntryDto> Places, IReadOnlyList<StageShareEntryDto> Shares, int LocalStages, long Epoch,
        bool IsEditorOpen, bool HasRoom, bool IsOwnMasked, IReadOnlyList<StageShareEntryDto> OthersHere, int Copies);

    public StageShareSyncService(ILogger<StageShareSyncService> logger, MareMediator mediator, StageShareManager manager, PlaceManager places)
    {
        _logger = logger;
        _mediator = mediator;
        _manager = manager;
        _places = places;
    }

    public MareMediator Mediator => _mediator;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting StageShareSyncService");
        _mediator.Subscribe<StagehandLocationChangedMessage>(this, OnLocationChanged);
        _mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => OnZoneSwitchStart());
        _mediator.Subscribe<StagehandAvailabilityChangedMessage>(this, OnAvailabilityChanged);
        _mediator.Subscribe<StagehandLocalStageEditedMessage>(this, msg => _manager.MarkLocalStageEdited(msg.FullPath));
        _mediator.Subscribe<StageEditSessionMessage>(this, msg =>
        {
            if (_manager.UpdateSession(msg.Session)) ReapplyCurrent(keepsMessages: true);
        });
        _mediator.Subscribe<DecorNpcSceneChangedMessage>(this, msg => _manager.MarkNpcsEdited(msg.SourceFile, msg.ChangedAt));
        _mediator.Subscribe<ConnectedMessage>(this, _ => OnConnected());
        _mediator.Subscribe<DisconnectedMessage>(this, _ => OnDisconnected());
        _mediator.Subscribe<StageSyncPreferenceChangedMessage>(this, _ => ReapplyCurrent());
        _mediator.Subscribe<ApplyDefaultsToAllSyncsMessage>(this, _ => ReapplyCurrent());
        _mediator.Subscribe<ShareUnsettledMessage>(this, OnShareUnsettled);
        _mediator.Subscribe<StagehandLocalStagesChangedMessage>(this, _ => Interlocked.Increment(ref _localStagesVersion));
        _mediator.Subscribe<PlacesChangedMessage>(this, _ => ReapplyCurrent());
        _mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => WatchOwnDecors());
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping StageShareSyncService");
        _mediator.UnsubscribeAll(this);
        CancelDebounce();
        _ownDecors.Stop();
        _lifetime.Stop();
        _reader.Stop();
        _manager.NotifyLocationLeft();
        try
        {
            await Task.WhenAny(_manager.RemoveAllAppliedAsync("arrêt"), Task.Delay(3000, cancellationToken)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Retrait des Stages à l'arrêt en échec");
        }
    }

    private void OnLocationChanged(StagehandLocationChangedMessage msg)
    {
        _manager.NotifyLocationLeft();
        if (_currentLocation != msg.Location) _manager.NotifyArrival();
        _currentLocation = msg.Location;
        _manager.RetrySession();
        ScheduleLocationSync(msg.Location);
    }

    private void OnZoneSwitchStart()
    {
        bool isInterrupted = Volatile.Read(ref _refreshesInFlight) > 0 || _manager.IsBusy;
        _manager.NotifyZoneSwitching();
        if (isInterrupted && _currentLocation is { } location)
            ScheduleLocationSync(location);
    }

    private void OnDisconnected()
    {
        _manager.NotifyLocationLeft();
        Fire(() => _manager.RemoveAllAppliedAsync("déconnexion"), "retrait à la déconnexion");
    }

    private void ScheduleLocationSync(StageLocationDto location)
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var previous = Interlocked.Exchange(ref _debounceCts, cts);
        previous?.Cancel();
        previous?.Dispose();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(LocationDebounceMs, token).ConfigureAwait(false);
                await _manager.RemoveAllAppliedAsync("changement de lieu", leftBehindOnly: true).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                await RefreshAsync(location, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogTrace("Synchro des Stages au changement de lieu annulée");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Synchro des Stages au changement de lieu en échec");
            }
        });
    }

    private void OnAvailabilityChanged(StagehandAvailabilityChangedMessage msg)
    {
        if (msg.Available)
        {
            Fire(ApplyAtCurrentLocationAsync, "synchro des Stages à l'arrivée de Stagehand");
            return;
        }
        _manager.ForgetApplied();
    }

    private void OnConnected()
    {
        Fire(async () =>
        {
            await Task.Delay(Random.Shared.Next(2000, 8000), _lifetime.Token).ConfigureAwait(false);
            await _manager.RefreshDelegationsAsync().ConfigureAwait(false);
        }, "lecture des décors confiés");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Random.Shared.Next(2000, 8000)).ConfigureAwait(false);
                await ApplyAtCurrentLocationAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogTrace("Synchro des Stages à la connexion remplacée par une lecture plus récente");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Synchro des Stages à la connexion en échec");
            }
        });
    }

    private void ReapplyCurrent(bool keepsMessages = false)
    {
        var location = _currentLocation ?? _manager.AppliedLocation;
        if (location == null) return;
        Fire(() => RefreshAsync(location.Value, keepsMessages: keepsMessages), "rafraîchissement des Stages");
    }

    private void WatchOwnDecors()
    {
        if (!_manager.IsStagehandAvailable) return;
        bool isEditorOpen = _manager.IsStagehandEditorOpen;
        _manager.NoteEditorOpen(isEditorOpen);
        _manager.WatchSession(isEditorOpen);
        if (!_places.IsFetched) return;
        var state = new OwnDecorsState(_places.Places, _manager.OwnStagesHere, Volatile.Read(ref _localStagesVersion), _manager.LocationEpoch,
            isEditorOpen && (_manager.OwnStagesHere.Count > 0 || _manager.HasCopiesHere), _manager.HasRoomForOwn, _manager.IsOwnMasked,
            _manager.AvailableStages, _manager.CopiesVersion);
        bool isRetry = state == _ownDecorsState;
        if (isRetry && Environment.TickCount64 < Interlocked.Read(ref _ownDecorsRetryAt)) return;
        _ownDecorsRetries = isRetry ? _ownDecorsRetries + 1 : 0;
        bool canRetry = _ownDecorsRetries < OwnDecorsMaxRetries;
        _ownDecorsState = state;
        Interlocked.Exchange(ref _ownDecorsRetryAt, long.MaxValue);

        _ownDecors.Renew();
        var token = _ownDecors.Token;
        HashSet<Guid> shownPlaces = [.. state.Places.Where(p => p is { IsActive: true, DecorEnabled: true }).Select(p => p.Id)];
        Fire(async () =>
        {
            await Task.Delay(OwnDecorsDebounceMs, token).ConfigureAwait(false);
            bool isComplete = false;
            try
            {
                isComplete = await _manager.ShowOwnAsync(shownPlaces, state.IsEditorOpen, token).ConfigureAwait(false);
            }
            finally
            {
                if (!isComplete && canRetry && !token.IsCancellationRequested)
                    Interlocked.Exchange(ref _ownDecorsRetryAt, Environment.TickCount64 + OwnDecorsRetryMs);
            }
        }, "Affichage de vos décors");
    }

    private void OnShareUnsettled(ShareUnsettledMessage msg)
    {
        if (msg.Element != PlaceElement.Decor || _currentLocation is not { } location) return;
        Fire(() => RefreshAsync(location, hasFailed: true), "reprise d'un Stage inachevé");
    }

    private async Task ApplyAtCurrentLocationAsync()
    {
        if (!_manager.IsStagehandAvailable) return;
        long epoch;
        StageLocationDto? location;
        do
        {
            epoch = _manager.LocationEpoch;
            location = await _manager.GetLocationAsync().ConfigureAwait(false);
        }
        while (epoch != _manager.LocationEpoch);
        if (location == null) return;
        _currentLocation = location;
        await RefreshAsync(location.Value).ConfigureAwait(false);
    }

    private Task RefreshAsync(StageLocationDto location, CancellationToken ct = default, bool hasFailed = false, bool keepsMessages = false)
        => _reader.ReadAsync(() => ReadAsync(location, ct, keepsMessages), () => _currentLocation == location, ct, hasFailed);

    private async Task<bool> ReadAsync(StageLocationDto location, CancellationToken ct, bool keepsMessages)
    {
        Interlocked.Increment(ref _refreshesInFlight);
        try
        {
            return await _manager.RefreshAvailableAsync(location, ct, keepsMessages).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _refreshesInFlight);
        }
    }

    private void Fire(Func<Task> operation, string description)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await operation().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogTrace("{Operation} : remplacé par une lecture plus récente", description);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Operation} en échec", description);
            }
        });
    }

    private void CancelDebounce()
    {
        var previous = Interlocked.Exchange(ref _debounceCts, null);
        if (previous == null) return;
        try
        {
            previous.Cancel();
            previous.Dispose();
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogTrace(ex, "Anti-rebond déjà libéré");
        }
    }
}
