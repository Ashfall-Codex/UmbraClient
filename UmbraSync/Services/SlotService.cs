using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.Group;
using UmbraSync.API.Dto.Slot;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Notification;

namespace UmbraSync.Services;

public class SlotService : MediatorSubscriberBase, IDisposable
{
    private readonly ApiController _apiController;
    private readonly UmbraConfigService _configService;
    private readonly TransientConfigService _transientConfigService;
    private readonly PairManager _pairManager;
    private readonly ChatService _chatService;
    private readonly NotificationTracker _notificationTracker;
    private SlotSyncshellDto? _currentSlotSyncshell;
    private bool _joinedViaSlot = false;
    public string? ActiveSlotGid => _joinedViaSlot && !IsRestoredSlotUnconfirmed ? _currentSlotSyncshell?.Gid : null;
    public string? ActiveSlotName => _joinedViaSlot && !IsRestoredSlotUnconfirmed ? _currentSlotSyncshell?.Name : null;
    public bool IsLeaveTimerRunning => _leaveTimerCts is { IsCancellationRequested: false };
    private CancellationTokenSource? _leaveTimerCts;
    private readonly HashSet<Guid> _declinedSlots = [];
    private CancellationTokenSource? _restoreCts;
    private bool _restoredSlotUnconfirmed;
    private bool IsRestoredSlotUnconfirmed => _restoredSlotUnconfirmed && _configService.Current.EnableSlotNotifications;

    public SlotService(ILogger<SlotService> logger, MareMediator mediator, ApiController apiController,
        UmbraConfigService configService, TransientConfigService transientConfigService,
        PairManager pairManager, ChatService chatService, NotificationTracker notificationTracker)
        : base(logger, mediator)
    {
        _apiController = apiController;
        _configService = configService;
        _transientConfigService = transientConfigService;
        _pairManager = pairManager;
        _chatService = chatService;
        _notificationTracker = notificationTracker;

        Mediator.Subscribe<ConnectedMessage>(this, (msg) =>
        {
            var uid = msg.Connection.User.UID;

            if (_transientConfigService.Current.PendingSlotLeaveGidPerUid.TryGetValue(uid, out var pendingGid))
            {
                Logger.LogInformation("Executing pending slot leave for GID {gid} after reconnect", pendingGid);
                _transientConfigService.Current.PendingSlotLeaveGidPerUid.Remove(uid);
                _transientConfigService.Save();
                _ = _apiController.GroupLeave(new GroupDto(new GroupData(pendingGid)));
                _currentSlotSyncshell = null;
                _joinedViaSlot = false;
                return;
            }

            if (_transientConfigService.Current.LastJoinedSlotSyncshellPerUid.TryGetValue(uid, out var lastJoined))
            {
                // Le slot restauré fait foi : c'est celui qu'on a rejoint, donc celui qu'il faudra
                // quitter. S'il diffère du slot détecté à proximité, la comparaison faite dans
                // OnHousingPositionUpdate s'en aperçoit et enclenche la sortie.
                if (_detectedSlotByDistance != null
                    && !string.Equals(_detectedSlotByDistance.AssociatedSyncshell?.Gid, lastJoined.Gid, StringComparison.Ordinal))
                {
                    Logger.LogInformation("Slot rejoint restauré ({restored}) alors qu'un autre slot est détecté à proximité ({detected}) : sortie du précédent à venir",
                        lastJoined.Name, _detectedSlotByDistance.SlotName);
                }

                _currentSlotSyncshell = lastJoined;
                _joinedViaSlot = true;
                _restoredSlotUnconfirmed = true;
                _restoreCts?.Cancel();
                _restoreCts = new CancellationTokenSource();
                if (_currentPlot is { } plot) _ = ConfirmRestoredPlotAsync(plot, _restoreCts.Token);
                Logger.LogInformation("Loaded last joined slot syncshell {name} for UID {uid}", lastJoined.Name, uid);
            }
            else
            {
                _currentSlotSyncshell = null;
                _joinedViaSlot = false;
            }
        });

        Mediator.Subscribe<HousingPlotEnteredMessage>(this, (msg) => _ = OnHousingPlotEntered(msg.LocationInfo));
        Mediator.Subscribe<HousingPlotLeftMessage>(this, (msg) => OnHousingPlotLeft());
        Mediator.Subscribe<HousingPositionUpdateMessage>(this, (msg) => OnHousingPositionUpdate(msg.ServerId, msg.TerritoryId, msg.DivisionId, msg.WardId, msg.Position));
        Mediator.Subscribe<DisconnectedMessage>(this, (msg) =>
        {
            if (IsLeaveTimerRunning && _currentSlotSyncshell != null)
            {
                Logger.LogInformation("Disconnected while leave timer was running, scheduling leave for syncshell {name}", _currentSlotSyncshell.Name);
                var uid = _apiController.UID;
                if (!string.IsNullOrEmpty(uid))
                {
                    _transientConfigService.Current.PendingSlotLeaveGidPerUid[uid] = _currentSlotSyncshell.Gid;
                    _transientConfigService.Current.LastJoinedSlotSyncshellPerUid.Remove(uid);
                    _transientConfigService.Save();
                }
            }
            _ = ClearState();
        });
        Mediator.Subscribe<GroupLeftMessage>(this, (msg) =>
        { 
            if (_currentSlotSyncshell != null && string.Equals(msg.Gid, _currentSlotSyncshell.Gid, StringComparison.Ordinal))
            {
                Logger.LogInformation("Leaving slot syncshell {name} because user left the group", _currentSlotSyncshell.Name);
                _currentSlotSyncshell = null;
                _joinedViaSlot = false;
                var uid = _apiController.UID;
                if (!string.IsNullOrEmpty(uid))
                {
                    _transientConfigService.Current.LastJoinedSlotSyncshellPerUid.Remove(uid);
                    _transientConfigService.Save();
                }
            }
            else
            {
                var uid = _apiController.UID;
                if (!string.IsNullOrEmpty(uid) &&
                    _transientConfigService.Current.LastJoinedSlotSyncshellPerUid.TryGetValue(uid, out var savedSlot) &&
                    string.Equals(msg.Gid, savedSlot.Gid, StringComparison.Ordinal))
                {
                    Logger.LogInformation("Clearing saved slot syncshell {name} because user left the group", savedSlot.Name);
                    _currentSlotSyncshell = null;
                    _joinedViaSlot = false;
                    _transientConfigService.Current.LastJoinedSlotSyncshellPerUid.Remove(uid);
                    _transientConfigService.Save();
                }
            }
        });
    }

    private SlotInfoResponseDto? _detectedSlotByDistance;
    private SlotInfoResponseDto? _lastNotifiedSlot;
    private Vector3 _lastQueryPosition = Vector3.Zero;
    private LocationInfo? _currentPlot;
    private (string Gid, uint ServerId, uint WardId)? _nearbySlot;
    private LocationInfo? _nearbySlotKeptIn;
    private float? _slotReferenceY;
    private int _consecutiveSlotMisses;
    private const int SlotMissThreshold = 3;
    private DateTime _leaveTimerStartUtc;
    private static readonly TimeSpan LeaveTimerDuration = TimeSpan.FromMinutes(5);
    public TimeSpan? LeaveTimeRemaining
    {
        get
        {
            if (!IsLeaveTimerRunning) return null;
            var elapsed = DateTime.UtcNow - _leaveTimerStartUtc;
            var remaining = LeaveTimerDuration - elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    private string? _slotTransitionLog;
    private void LogSlotTransitionOnce(string message)
    {
        if (string.Equals(_slotTransitionLog, message, StringComparison.Ordinal)) return;
        _slotTransitionLog = message;
        Logger.LogInformation("{message}", message);
    }

    private async void OnHousingPositionUpdate(uint serverId, uint territoryId, uint divisionId, uint wardId, Vector3 position)
    {
        try
        {
            await OnHousingPositionUpdateAsync(serverId, territoryId, divisionId, wardId, position).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Slot: échec du traitement de la position (territory={territory}, ward={ward})", territoryId, wardId);
        }
    }

    private async Task OnHousingPositionUpdateAsync(uint serverId, uint territoryId, uint divisionId, uint wardId, Vector3 position)
    {
        if (!_configService.Current.EnableSlotNotifications)
        {
            // En Information et une seule fois : ce réglage désactive toute la détection de sortie,
            // y compris le timer d'auto-départ, et rien ne le signalait dans le journal.
            LogSlotTransitionOnce("Slot: notifications désactivées, aucune détection de sortie");
            return;
        }
        // Utiliser wardId > 0 pour détecter toute zone résidentielle (extérieur, intérieur, lobby d'appartements)
        // au lieu d'une liste hardcodée de territoryId qui peut devenir obsolète
        if (wardId == 0)
        {
            if (!HasSlotState)
            {
                LogSlotTransitionOnce("Slot: hors zone résidentielle, aucun état de slot à libérer");
                return;
            }
            if (!_apiController.IsConnected)
            {
                LogSlotTransitionOnce("Slot: hors zone résidentielle mais déconnecté, sortie différée");
                return;
            }

            LogSlotTransitionOnce($"Slot: sortie de zone résidentielle (territory={territoryId}, "
                + $"joinedViaSlot={_joinedViaSlot}, syncshell={_currentSlotSyncshell?.Name ?? "aucune"}, "
                + $"plot={(_currentPlot == null ? "null" : "non-null")}, timerEnCours={IsLeaveTimerRunning})");
            _currentPlot = null;
            _lastQueryPosition = Vector3.Zero;
            _nearbySlot = null;
            HandleSlotOutOfRange("hors zone résidentielle");
            return;
        }

        _slotTransitionLog = null;
        var dx = position.X - _lastQueryPosition.X;
        var dz = position.Z - _lastQueryPosition.Z;
        if (dx * dx + dz * dz < 4.0f && !IsRestoredSlotUnconfirmed) return;
        if (!_apiController.IsConnected)
        {
            Logger.LogTrace("Slot: non connecté au serveur");
            return;
        }

        _lastQueryPosition = position;
        var queryY = _slotReferenceY ?? position.Y;
        Logger.LogDebug("Slot: requête SlotGetNearby - Server={server} Territory={territory} Division={division} Ward={ward} Pos=({x},{y},{z})",
            serverId, territoryId, divisionId, wardId, position.X, queryY, position.Z);
        try
        {
            var slotInfo = await _apiController.SlotGetNearby(serverId, territoryId, divisionId, wardId, position.X, queryY, position.Z).ConfigureAwait(false);

            // Vérification côté client: s'assurer que le slot correspond à notre ward actuel.
            // On ne compare PAS la division : son encodage est incohérent entre l'ancien code,
            // la création récente et la valeur runtime (principale/annexe), ce qui rejetait à tort
            // des slots valides (notamment les parcelles en annexe). Le serveur a déjà filtré par
            // proximité de coordonnées, et le ward suffit à garantir la bonne zone résidentielle.
            if (slotInfo?.Location != null && wardId > 0 && slotInfo.Location.WardId != wardId)
            {
                Logger.LogDebug("SlotGetNearby returned slot for Ward {slotWard}, but we are in Ward {currentWard}. Ignoring.",
                    slotInfo.Location.WardId, wardId);
                slotInfo = null;
            }
            if (slotInfo != null)
            {
                Logger.LogDebug("SlotGetNearby result: {name} (ID: {id})", slotInfo.SlotName, slotInfo.SlotId);
                _nearbySlot = slotInfo.AssociatedSyncshell is { } nearby ? (nearby.Gid, serverId, wardId) : null;
                _nearbySlotKeptIn = null;
                _restoredSlotUnconfirmed = false;
            }

            // Si on détecte un slot à proximité
            if (slotInfo != null)
            {
                // Le slot détecté n'est pas forcément celui qu'on a rejoint : on peut se trouver dans
                // l'établissement de quelqu'un d'autre. Remettre le compteur à zéro sans vérifier
                // suspendait la sortie du slot rejoint tant qu'on était dans un établissement — même
                // étranger — et le timer ne démarrait jamais.
                if (_joinedViaSlot && _currentSlotSyncshell != null
                    && !string.Equals(slotInfo.AssociatedSyncshell?.Gid, _currentSlotSyncshell.Gid, StringComparison.Ordinal))
                {
                    LogSlotTransitionOnce($"Slot: « {slotInfo.SlotName} » détecté, différent du slot rejoint "
                        + $"« {_currentSlotSyncshell.Name} » — sortie du précédent en cours");

                    // Pas de debounce ici : celui de HandleSlotOutOfRange absorbe les faux négatifs de
                    // la détection par distance, alors qu'on a bien reçu un slot — un autre, ce qui est
                    // une certitude. Il serait de toute façon inatteignable : le tick sort en amont
                    // tant que le joueur n'a pas parcouru 2 yalms, donc un joueur immobile restait
                    // bloqué à 1/3 et ne quittait jamais le slot précédent.
                    _slotReferenceY = null;
                    _detectedSlotByDistance = null;
                    if (_leaveTimerCts == null) StartLeaveTimer();
                    return;
                }

                _consecutiveSlotMisses = 0;
                _slotTransitionLog = null;
                _slotReferenceY ??= position.Y;

                // Si un timer de sortie était en cours, on l'annule puisqu'on est de nouveau à proximité
                if (Interlocked.Exchange(ref _leaveTimerCts, null) is { } runningTimer)
                {
                    Logger.LogInformation("Player back in range of a Slot, canceling leave timer");
                    await runningTimer.CancelAsync().ConfigureAwait(false);
                    runningTimer.Dispose();

                    if (_currentSlotSyncshell != null)
                    {
                        var msg = string.Format(Loc.Get("Slot.Toast.BackInRange"), _currentSlotSyncshell.Name);
                        Mediator.Publish(new NotificationMessage(Loc.Get("SlotPopup.Title"), msg, MareConfiguration.Models.NotificationType.Info));
                        _chatService.Print(msg);
                    }
                }

                // Si on a déjà rejoint via Slot, on ne fait rien de plus
                if (_joinedViaSlot) return;

                // Si on n'avait pas encore détecté ce slot par distance
                if (_detectedSlotByDistance == null)
                {
                    if (_declinedSlots.Contains(slotInfo.SlotId))
                    {
                        Logger.LogDebug("Slot {id} is in declined list, ignoring", slotInfo.SlotId);
                        return;
                    }

                    _detectedSlotByDistance = slotInfo;
                    if (slotInfo.AssociatedSyncshell != null)
                    {
                        _currentSlotSyncshell = slotInfo.AssociatedSyncshell;
                        var isMember = _pairManager.Groups.Any(g => string.Equals(g.Key.GID, slotInfo.AssociatedSyncshell.Gid, StringComparison.Ordinal));
                        Logger.LogDebug("Slot {name} member status: {isMember}", slotInfo.SlotName, isMember);
                        if (isMember)
                        {
                            if (_lastNotifiedSlot?.SlotId != slotInfo.SlotId)
                            {
                                _lastNotifiedSlot = slotInfo;
                                Mediator.Publish(new NotificationMessage(Loc.Get("SlotPopup.Title"), string.Format(Loc.Get("Slot.Toast.Welcome"), slotInfo.SlotName), MareConfiguration.Models.NotificationType.Info));
                            }
                        }
                        else if (!CanJoinMoreGroups())
                        {
                            NotifyMaxGroupsReached(slotInfo);
                        }
                        else
                        {
                            Logger.LogDebug("Publishing OpenSlotPromptMessage for slot {name} (not a member)", slotInfo.SlotName);
                            _lastNotifiedSlot = slotInfo;
                            Mediator.Publish(new OpenSlotPromptMessage(slotInfo));
                        }
                    }
                }
            }
            else if (slotInfo == null)
            {
                // Si on est à l'intérieur d'un housing, les coordonnées intérieures ne correspondent plus
                // au slot extérieur. On préserve l'état et on laisse la détection par distance reprendre
                // quand le joueur ressortira.
                if (_currentPlot != null)
                {
                    return;
                }

                HandleSlotOutOfRange("aucun slot à proximité");
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error in OnHousingPositionUpdate");
        }
    }
    
    private bool HasSlotState => _joinedViaSlot || _detectedSlotByDistance != null
        || _slotReferenceY != null || _consecutiveSlotMisses > 0;
    private void HandleSlotOutOfRange(string reason)
    {
        _consecutiveSlotMisses++;
        if (_consecutiveSlotMisses < SlotMissThreshold)
        {
            Logger.LogDebug("Slot miss {count}/{threshold} ({reason}), debounce en cours", _consecutiveSlotMisses, SlotMissThreshold, reason);
            return;
        }

        _nearbySlot = null;
        _restoredSlotUnconfirmed = false;

        // Si on était dans un slot via le système de Slot, on lance le timer de 5 minutes si on s'éloigne
        if (_joinedViaSlot && _currentSlotSyncshell != null && _leaveTimerCts == null)
        {
            Logger.LogInformation("Slot hors portée ({reason}), démarrage du timer de sortie", reason);
            StartLeaveTimer();
        }
        _slotReferenceY = null;

        if (_detectedSlotByDistance != null && _lastNotifiedSlot?.SlotId == _detectedSlotByDistance.SlotId)
        {
            var isMember = _pairManager.Groups.Any(g => _detectedSlotByDistance.AssociatedSyncshell != null && string.Equals(g.Key.GID, _detectedSlotByDistance.AssociatedSyncshell.Gid, StringComparison.Ordinal));
            if (isMember && !_joinedViaSlot)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("SlotPopup.Title"), string.Format(Loc.Get("Slot.Toast.Leaving"), _detectedSlotByDistance.SlotName), MareConfiguration.Models.NotificationType.Info));
            }
            _lastNotifiedSlot = null;
        }
        _detectedSlotByDistance = null;
        _consecutiveSlotMisses = 0;
    }
    
    public void NotifySlotZoneLeft()
    {
        if (!HasSlotState) return;
        HandleSlotOutOfRange("zone d'établissement quittée");
    }

    private async Task ClearState()
    {
        var restoreCts = Interlocked.Exchange(ref _restoreCts, null);
        _restoredSlotUnconfirmed = false;
        if (restoreCts != null) await restoreCts.CancelAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _leaveTimerCts, null) is { } runningTimer)
        {
            await runningTimer.CancelAsync().ConfigureAwait(false);
            runningTimer.Dispose();
        }
        _declinedSlots.Clear();
        _detectedSlotByDistance = null;
        _lastNotifiedSlot = null;
        _lastQueryPosition = Vector3.Zero;
        if (_currentPlot == null) _nearbySlot = null;
        _nearbySlotKeptIn = _nearbySlot == null ? null : _nearbySlotKeptIn ?? _currentPlot;
        _slotReferenceY = null;
        _consecutiveSlotMisses = 0;
        _currentSlotSyncshell = null;
        _joinedViaSlot = false;
    }

    public void MarkJoinedViaSlot(SlotSyncshellDto syncshell)
    {
        _currentSlotSyncshell = syncshell;
        _joinedViaSlot = true;
        _restoredSlotUnconfirmed = false;
        var uid = _apiController.UID;
        if (!string.IsNullOrEmpty(uid))
        {
            _transientConfigService.Current.LastJoinedSlotSyncshellPerUid[uid] = syncshell;
            _transientConfigService.Save();
        }
        Logger.LogInformation("Syncshell {name} marked as joined via Slot", syncshell.Name);
    }

    private async Task OnHousingPlotEntered(LocationInfo location)
    {
        try
        {
            await OnHousingPlotEnteredAsync(location).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Slot: échec du traitement de l'entrée dans un logement");
        }
    }

    private async Task ConfirmRestoredPlotAsync(LocationInfo plot, CancellationToken token)
    {
        try
        {
            await Task.Delay(Random.Shared.Next(2000, 8000), token).ConfigureAwait(false);
            if (!_restoredSlotUnconfirmed || !_apiController.IsConnected || _currentPlot != plot) return;
            await OnHousingPlotEnteredAsync(plot).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("Slot: vérification du slot restauré annulée");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Slot: échec de la vérification du slot restauré");
        }
    }

    private async Task<SlotInfoResponseDto?> FindPlotSlotAsync(LocationInfo location)
    {
        var slotLocation = new SlotLocationDto
        {
            ServerId = location.ServerId,
            TerritoryId = HousingDistricts.OutdoorTerritoryOf(location.TerritoryId),
            DivisionId = location.DivisionId,
            WardId = location.WardId,
            PlotId = location.HouseId
        };

        var slotInfo = await _apiController.SlotGetInfo(slotLocation).ConfigureAwait(false);
        if (slotInfo != null || slotLocation.TerritoryId == location.TerritoryId) return slotInfo;

        return await _apiController.SlotGetInfo(slotLocation with { TerritoryId = location.TerritoryId }).ConfigureAwait(false);
    }

    private bool WasNearJoinedSlot(LocationInfo location)
        => _nearbySlot is { } nearby && nearby.ServerId == location.ServerId && nearby.WardId == location.WardId
            && string.Equals(nearby.Gid, _currentSlotSyncshell?.Gid, StringComparison.Ordinal)
            && (_nearbySlotKeptIn is not { } plot || IsSamePlot(plot, location));

    private static bool IsSamePlot(LocationInfo a, LocationInfo b)
        => a.ServerId == b.ServerId && a.WardId == b.WardId && a.DivisionId == b.DivisionId && a.HouseId == b.HouseId
            && HousingDistricts.OutdoorTerritoryOf(a.TerritoryId) == HousingDistricts.OutdoorTerritoryOf(b.TerritoryId);

    private async Task OnHousingPlotEnteredAsync(LocationInfo location)
    {
        if (!_configService.Current.EnableSlotNotifications) return;
        // Utiliser WardId > 0 pour couvrir toutes les zones résidentielles
        if (location.WardId == 0) return;

        Logger.LogInformation("Entered housing plot: {location}", location);
        _currentPlot = location;

        var slotInfo = await FindPlotSlotAsync(location).ConfigureAwait(false);
        _restoredSlotUnconfirmed = false;
        if (slotInfo != null)
        {
            Logger.LogDebug("SlotGetInfo (plot) result: {name} (ID: {id})", slotInfo.SlotName, slotInfo.SlotId);
        }
        else
        {
            Logger.LogTrace("SlotGetInfo (plot): No slot found for plot {id}", location.HouseId);
        }

        // Entrer dans une parcelle ne ramène pas dans le slot rejoint : ce peut être sa propre maison,
        // sur un autre monde. Annuler le timer ici sans regarder laquelle le relançait à chaque sortie,
        // et la syncshell du slot rejoint n'était jamais quittée.
        if (_joinedViaSlot && _currentSlotSyncshell != null
            && !(slotInfo == null && WasNearJoinedSlot(location))
            && !string.Equals(slotInfo?.AssociatedSyncshell?.Gid, _currentSlotSyncshell.Gid, StringComparison.Ordinal))
        {
            LogSlotTransitionOnce($"Slot: entrée dans une parcelle ({slotInfo?.SlotName ?? "sans slot"}) qui n'est pas celle du slot rejoint "
                + $"« {_currentSlotSyncshell.Name} » — sortie du précédent en cours");
            if (_leaveTimerCts == null) StartLeaveTimer();
            return;
        }

        if (Interlocked.Exchange(ref _leaveTimerCts, null) is { } runningTimer)
        {
            await runningTimer.CancelAsync().ConfigureAwait(false);
            runningTimer.Dispose();
        }

        if (slotInfo != null)
        {
            if (_declinedSlots.Contains(slotInfo.SlotId))
            {
                Logger.LogDebug("Slot {id} is in declined list, ignoring", slotInfo.SlotId);
                return;
            }

            Logger.LogInformation("Slot detected: {name}", slotInfo.SlotName);
            if (_joinedViaSlot || _lastNotifiedSlot?.SlotId == slotInfo.SlotId) return;

            if (slotInfo.AssociatedSyncshell != null)
            {
                _currentSlotSyncshell = slotInfo.AssociatedSyncshell;
                var isMember = _pairManager.Groups.Any(g => string.Equals(g.Key.GID, slotInfo.AssociatedSyncshell.Gid, StringComparison.Ordinal));
                Logger.LogDebug("Slot {name} member status: {isMember}", slotInfo.SlotName, isMember);
                if (isMember)
                {
                    if (_lastNotifiedSlot?.SlotId != slotInfo.SlotId)
                    {
                        _lastNotifiedSlot = slotInfo;
                        Mediator.Publish(new NotificationMessage(Loc.Get("SlotPopup.Title"), string.Format(Loc.Get("Slot.Toast.Welcome"), slotInfo.SlotName), MareConfiguration.Models.NotificationType.Info));
                    }
                }
                else if (!CanJoinMoreGroups())
                {
                    NotifyMaxGroupsReached(slotInfo);
                }
                else
                {
                    Logger.LogInformation("Publishing OpenSlotPromptMessage for slot {name} (not a member)", slotInfo.SlotName);
                    _lastNotifiedSlot = slotInfo;
                    Mediator.Publish(new OpenSlotPromptMessage(slotInfo));
                }
            }
        }
    }

    private bool CanJoinMoreGroups()
    {
        int max = _apiController.ServerInfo.MaxGroupsJoinedByUser;
        return max <= 0 || _pairManager.GroupPairs.Count < max;
    }

    private void NotifyMaxGroupsReached(SlotInfoResponseDto slotInfo)
    {
        if (_lastNotifiedSlot?.SlotId == slotInfo.SlotId) return;
        _lastNotifiedSlot = slotInfo;
        Logger.LogInformation("Slot {name} : limite de syncshells atteinte ({count}/{max}), popup non affiché",
            slotInfo.SlotName, _pairManager.GroupPairs.Count, _apiController.ServerInfo.MaxGroupsJoinedByUser);
        Mediator.Publish(new NotificationMessage(Loc.Get("SlotPopup.Title"),
            string.Format(Loc.Get("Slot.Toast.MaxGroupsReached"), slotInfo.SlotName, _apiController.ServerInfo.MaxGroupsJoinedByUser),
            MareConfiguration.Models.NotificationType.Warning));
    }

    private void StartLeaveTimer()
    {
        if (_currentSlotSyncshell != null && _joinedViaSlot)
        {
            if (_leaveTimerCts != null) return;
            var gid = _currentSlotSyncshell.Gid;
            var group = _pairManager.Groups.Values.FirstOrDefault(g => string.Equals(g.Group.GID, gid, StringComparison.Ordinal));
            if (group == null)
            {
                Logger.LogInformation("User is no longer a member of syncshell {name}, clearing slot state", _currentSlotSyncshell.Name);
                _currentSlotSyncshell = null;
                _joinedViaSlot = false;
                var uid = _apiController.UID;
                if (!string.IsNullOrEmpty(uid))
                {
                    _transientConfigService.Current.LastJoinedSlotSyncshellPerUid.Remove(uid);
                    _transientConfigService.Save();
                }
                return;
            }
            
            // Si l'utilisateur est le propriétaire de la Syncshell, on ne l'éjecte pas
            if (string.Equals(group.Owner.UID, _apiController.UID, StringComparison.Ordinal))
            {
                Logger.LogInformation("User is owner of syncshell {name}, skipping leave timer", _currentSlotSyncshell.Name);
                return;
            }

            Logger.LogInformation("Starting 5 minute leave timer for syncshell {name}", _currentSlotSyncshell.Name);
            var title = Loc.Get("SlotPopup.Title");
            var message = string.Format(Loc.Get("Slot.Toast.AutoLeaveStarting"), _currentSlotSyncshell.Name);
            Logger.LogDebug("Publishing leave notification: {title} - {message}", title, message);

            Mediator.Publish(new DualNotificationMessage(title, message, MareConfiguration.Models.NotificationType.Warning));
            _notificationTracker.Upsert(NotificationEntry.SlotLeaving(_currentSlotSyncshell.Name, DateTime.Now + LeaveTimerDuration));

            _leaveTimerStartUtc = DateTime.UtcNow;
            var timerCts = new CancellationTokenSource();
            var token = timerCts.Token;
            _leaveTimerCts = timerCts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(LeaveTimerDuration, token).ConfigureAwait(false);
                    await LeaveSlotSyncshell().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Logger.LogInformation("Leave timer canceled");
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Slot: échec de la sortie automatique de la syncshell");
                }
                finally
                {
                    var running = Interlocked.CompareExchange(ref _leaveTimerCts, null, timerCts);
                    if (running == null || running == timerCts)
                        _notificationTracker.Remove(NotificationCategory.UserStatus, NotificationEntry.SlotLeavingId);
                }
            }, token);
        }
    }

    private void OnHousingPlotLeft()
    {
        Logger.LogInformation("Left housing plot");
        _currentPlot = null;
        // Ne pas envoyer de notification ni démarrer le timer ici.
        // Le joueur retourne à l'extérieur où la détection par distance (OnHousingPositionUpdate)
        // reprendra automatiquement au prochain tick de position.
        // Si le slot est toujours à proximité, aucune notification de sortie ne sera envoyée.
        // Si le joueur s'éloigne réellement, la logique de détection par distance s'en chargera.
    }

    private async Task LeaveSlotSyncshell()
    {
        if (_currentSlotSyncshell != null)
        {
            var syncshellName = _currentSlotSyncshell.Name;
            Logger.LogInformation("Leaving slot syncshell {name} due to inactivity", syncshellName);
            await _apiController.GroupLeave(new GroupDto(new GroupData(_currentSlotSyncshell.Gid))).ConfigureAwait(false);
            _currentSlotSyncshell = null;
            _joinedViaSlot = false;
            var uid = _apiController.UID;
            if (!string.IsNullOrEmpty(uid))
            {
                _transientConfigService.Current.LastJoinedSlotSyncshellPerUid.Remove(uid);
                _transientConfigService.Save();
            }

            // Notification toast et centre de notifications
            var msg = string.Format(Loc.Get("Slot.Toast.AutoLeft"), syncshellName);
            Mediator.Publish(new NotificationMessage(Loc.Get("SlotPopup.Title"), msg, MareConfiguration.Models.NotificationType.Info));
            _chatService.Print(msg);
        }
    }

    public void DeclineSlot(SlotInfoResponseDto slotInfo)
    {
        _declinedSlots.Add(slotInfo.SlotId);
        var msg = string.Format(Loc.Get("Slot.Decline.Notification"), slotInfo.SlotName);
        Mediator.Publish(new NotificationMessage(Loc.Get("SlotPopup.Title"), msg, MareConfiguration.Models.NotificationType.Info));
        _chatService.Print(msg);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            UnsubscribeAll();
            CancelQuietly(Interlocked.Exchange(ref _leaveTimerCts, null));
            CancelQuietly(Interlocked.Exchange(ref _restoreCts, null));
        }
    }

    private void CancelQuietly(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Slot: annulation ignorée à la fermeture");
        }
    }
}
