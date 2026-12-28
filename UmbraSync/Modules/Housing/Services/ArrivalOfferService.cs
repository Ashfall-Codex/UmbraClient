using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Numerics;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.DecorCatalog;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.WebAPI.SignalR;

namespace UmbraSync.Modules.Housing.Services;

public sealed class ArrivalOfferService(ILogger<ArrivalOfferService> logger, MareMediator mediator, ApiController apiController,
    UmbraConfigService configService, PairManager pairManager, DalamudUtilService dalamudUtil, VisitShareSource visits,
    StageShareManager stages, DecorCatalogManager catalog, ArrivalConsent consent, VisitSwitches switches) : IHostedService, IMediatorSubscriber
{
    private const int GatherDelayMs = 1500;
    private const int SizePatienceMs = 3000;
    private const int ReadinessRetryDelayMs = 500;
    private const int ListingPatienceMs = 8000;
    private const int PlacePatienceMs = 3000;
    private const int LoadingPatienceMs = 90_000;
    private const int LocateRetryDelayMs = 60_000;
    private const int LocateAgainDelayMs = 2000;
    private const int MaxImmediateReadings = 2;
    private const int MaxRetryDoublings = 4;
    private const int MaxLocatedShares = 40;
    private const int MaxDecorReadings = 3;
    private const float LookAgainDistance = 30f;
    private const int MaxDecorsLogged = 3;

    private readonly Lock _lock = new();
    private readonly HousingVisitScope _stay = new();
    private readonly HousingVisitScope _evaluation = new();
    private readonly HousingVisitScope _decorChoice = new();
    private readonly SharedListReader _catalogReader = new();
    private LocationInfo? _here;
    private IReadOnlyList<DecorCatalogEntryDto> _decorsHere = [];
    private ArrivalOffer? _current;
    private readonly HashSet<PlaceElement> _listed = [];
    private readonly HashSet<Guid> _answered = [];
    private readonly HashSet<Guid> _replaced = [];
    private readonly List<Vector3> _answeredFrom = [];
    private readonly HashSet<Guid> _answeredPlaces = [];
    private readonly HashSet<Guid> _decorsAccepted = [];
    private Vector3? _hiddenFrom;
    private readonly ConcurrentDictionary<Guid, (DateTime ModifiedUtc, IReadOnlyList<Vector3> Points)> _spots = new();
    private readonly ArrivalRange _range = new();
    private int _decorsBeingShown;
    private int _connections;
    private int _failedReadings;
    private readonly Dictionary<Guid, (int Connection, int Attempts, long At)> _unreached = [];
    private (Guid? Id, uint Territory) _chosenDecor;
    private readonly Dictionary<Guid, string> _chosenWhileOff = [];
    private long _enteredAt;
    private volatile bool _isLooking;
    private int _evaluations;
    private int _gathering;

    public MareMediator Mediator => mediator;

    public ArrivalOffer? Current => Volatile.Read(ref _current);

    public uint OutdoorTerritory
    {
        get
        {
            lock (_lock) return _here is { } here && OutdoorAreas.IsOutdoor(here) ? here.TerritoryId : 0;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        consent.Declined += OnDeclined;
        stages.Displaced += OnDisplaced;
        switches.Changed += OnSwitched;
        mediator.Subscribe<HousingPlotEnteredMessage>(this, msg => OnEntered(msg.LocationInfo));
        mediator.Subscribe<OutdoorAreaEnteredMessage>(this, msg => OnEntered(msg.LocationInfo));
        mediator.Subscribe<HousingPlotLeftMessage>(this, _ => OnLeft());
        mediator.Subscribe<OutdoorAreaLeftMessage>(this, _ => OnLeft());
        mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => OnZoneSwitching());
        mediator.Subscribe<StagehandLocationChangedMessage>(this, _ => Unlist(PlaceElement.Decor));
        mediator.Subscribe<OutdoorAreaSettledMessage>(this, _ => OnSettled());
        mediator.Subscribe<ConnectedMessage>(this, _ =>
        {
            Interlocked.Increment(ref _connections);
            lock (_lock) _listed.Clear();
            Fire(() => ListDecorsAsync(Random.Shared.Next(2000, 8000)), "Décors du catalogue de la zone");
        });
        mediator.Subscribe<DisconnectedMessage>(this, _ => OnDisconnected());
        mediator.Subscribe<StagehandAvailabilityChangedMessage>(this, msg =>
        {
            if (msg.Available) OnStagehandBack();
            else OnStagehandLost();
        });
        mediator.Subscribe<StageSyncPreferenceChangedMessage>(this, _ => OnDecorsSwitched());
        mediator.Subscribe<HousingPositionUpdateMessage>(this, OnMoved);
        mediator.Subscribe<LocalSharesListedMessage>(this, msg => OnListed(msg.Element));
        mediator.Subscribe<StageAppliedMessage>(this, msg =>
        {
            if (stages.OwnStagesHere.Any(s => s.Id == msg.ShareId)) Reconsider();
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        mediator.UnsubscribeAll(this);
        consent.Declined -= OnDeclined;
        stages.Displaced -= OnDisplaced;
        switches.Changed -= OnSwitched;
        _stay.Stop();
        _evaluation.Stop();
        _decorChoice.Stop();
        _catalogReader.Stop();
        Volatile.Write(ref _current, null);
        return Task.CompletedTask;
    }

    public void Reconsider()
    {
        _isLooking = false;
        var token = _evaluation.Renew();
        int evaluation = Interlocked.Increment(ref _evaluations);
        Interlocked.Exchange(ref _gathering, evaluation);
        Fire(async () =>
        {
            try
            {
                await EvaluateAsync(evaluation, token).ConfigureAwait(false);
            }
            finally
            {
                EndGathering(evaluation);
            }
        }, "Proposition à l'arrivée");
    }

    private void EndGathering(int evaluation) => Interlocked.CompareExchange(ref _gathering, 0, evaluation);

    public bool IsLoadPending(PlaceKey here, IReadOnlyCollection<Guid> places)
    {
        if (!apiController.IsConnected) return false;
        if (PlaceHere() is not { } known || known.Area != here.Area || !IsPlaceListed() || Volatile.Read(ref _gathering) != 0) return true;
        return visits.At(here).Any(s => s.PlaceId is { } place && places.Contains(place) && consent.IsAccepted(s.Id, s.ModifiedUtc)
            && !consent.IsQuiet(s.Id) && !visits.IsShown(s) && visits.CanShow(s.Element) && !visits.Replaces(s));
    }

    public void ApplyOptions()
    {
        if (configService.Current.ArrivalOfferMode != ArrivalOfferMode.Automatic) consent.ForgetAutomatic();
        lock (_lock)
        {
            _answeredFrom.Clear();
            _answeredPlaces.Clear();
            _current = null;
        }
        Reconsider();
    }

    public void Postpone()
    {
        if (Current == null && !_isLooking) return;
        lock (_lock) _current = null;
        Reconsider();
    }

    public void RefreshCatalog() => Fire(() => ListDecorsAsync(0), "Décors du catalogue de la zone");

    public void Accept(ArrivalOffer offer)
    {
        if (!Answer(offer, offer.IsSingle)) return;

        if (!offer.IsSingle)
        {
            Refuse(offer);
            Reconsider();
            mediator.Publish(new OpenArrivalHubMessage(offer.FromCatalog, offer.Outdoor));
            return;
        }

        HashSet<PlaceElement> elements = offer.FromCatalog ? [PlaceElement.Decor] : [.. offer.Elements];
        MarkReplaced(elements, offer.Ids);
        if (elements.Contains(PlaceElement.Decor)) RenewDecorChoice(offer.FromCatalog ? offer.Decors[0].Id : null);
        var choice = _decorChoice.Token;
        if (offer.FromCatalog) Fire(() => ShowDecorAsync(offer.Decors[0], notify: true, choice), "Affichage du décor proposé");
        else Fire(() => ShowPacksAsync(offer.Packs, automatic: false), "Affichage du lieu proposé");
        Reconsider();
    }

    public void Dismiss(ArrivalOffer offer)
    {
        if (!Answer(offer)) return;
        Refuse(offer);
        Reconsider();
    }

    private void Refuse(ArrivalOffer offer)
    {
        foreach (var id in offer.Ids) consent.Decline(id);
        if (offer.FromCatalog || PlaceHere() is not { } here) return;

        var packs = PacksNear(here, offer.Outdoor);
        foreach (var offered in offer.Packs.Select(p => p.Pack))
        {
            var keys = offered.GetConsentKeys();
            List<VisitPack> refused = [offered, .. packs.Where(p => p.GetConsentKeys().Overlaps(keys))];
            List<VisitShare> shares = [.. refused.SelectMany(p => p.Shares)];
            var from = refused.Exists(IsOfferedWhole) ? null : _range.Around(shares.Select(s => s.Id).Distinct());
            consent.DeclinePack(refused.SelectMany(p => p.GetConsentKeys()), from, shares.Where(IsKept).Select(s => s.Id));
        }
    }

    public void Expire(ArrivalOffer offer)
    {
        if (Answer(offer)) Reconsider();
    }

    public void AcceptPackByHand(VisitPack pack, IEnumerable<VisitShare> shares)
    {
        consent.CallHere(ShownPartOf(pack).Select(s => s.Id));
        AcceptPack(pack, shares);
    }

    private void AcceptPack(VisitPack pack, IEnumerable<VisitShare> shares) => consent.AcceptPack(pack, shares.Concat(ShownPartOf(pack)));

    private List<VisitShare> ShownPartOf(VisitPack pack)
        => PlaceHere() is { } here
            ? [.. PacksAt(here).Where(p => string.Equals(p.ConsentKey, pack.ConsentKey, StringComparison.Ordinal)).SelectMany(p => p.Shares).Where(visits.IsShown)]
            : [];

    public void ShowDecor(DecorCatalogEntryDto decor)
    {
        RememberWhileOff(decor.Id, decor.OwnerUid);
        Supersede(decor.Id, PlaceElement.Decor);
        var choice = _decorChoice.Token;
        Fire(async () =>
        {
            if (await WaitForPlaceAsync(choice).ConfigureAwait(false))
                await ShowDecorAsync(decor, notify: false, choice).ConfigureAwait(false);
        }, "Affichage d'un décor du catalogue");
    }

    public void Supersede(Guid shownId, PlaceElement element, bool isPicked = true)
    {
        if (isPicked && PlaceHere() is { } here && Array.Find(ListedAt(here), p => p.Shares.Any(s => s.Id == shownId)) is { } pack)
            switches.Choose(pack, pack.Shares.First(s => s.Id == shownId));
        if (element == PlaceElement.Decor)
        {
            RenewDecorChoice(shownId);
            if (stages.AppliedStages.FirstOrDefault(a => a.ShareId == shownId) is { } applied) RememberWhileOff(shownId, applied.OwnerUid);
        }
        MarkReplaced([element], [shownId]);
        if (element == PlaceElement.Decor && stages.AppliedStages.Any(a => a.ShareId == shownId)) ReleaseKeptDecor(shownId);
        consent.ChooseByHand(shownId);
        lock (_lock)
        {
            _answered.Remove(shownId);
            _replaced.Remove(shownId);
            if (_current?.Ids.Contains(shownId) == true) _current = null;
        }
        Reconsider();
    }

    public void Decline(VisitShare share) => consent.Decline(share.Id, keepPack: true);

    private void OnSwitched()
    {
        lock (_lock)
        {
            if (_current?.Packs.Any(p => p.Shares.Any(s => IsSwitchedOff(p.Pack, s.Element))) == true) _current = null;
        }
        Reconsider();
    }

    private void OnDeclined(Guid shareId)
    {
        lock (_lock)
        {
            _hiddenFrom = _range.Position;
            if (_current?.Ids.Contains(shareId) != true) return;
            _current = null;
        }
        Reconsider();
    }

    private void OnDisplaced(Guid shareId)
    {
        lock (_lock) _replaced.Add(shareId);
        ForgetReplacedAway();
    }

    private PlaceKey? PlaceHere()
    {
        LocationInfo? here;
        lock (_lock) here = _here;
        return here is { } location ? PlaceKey.From(location) : null;
    }

    private IEnumerable<PlaceElement> ChosenByHandAwayFrom(IReadOnlyList<VisitPack> packs)
    {
        List<(Guid Id, PlaceElement Element)> elements = [];
        if (!stages.ShowsSeveral)
        {
            elements.AddRange(stages.AppliedStages.Where(a => a.Visible).Select(a => (a.ShareId, PlaceElement.Decor)));
            if (consent.AcceptedDecorAt((int)OutdoorTerritory) is { } kept) elements.Add((kept, PlaceElement.Decor));
        }
        if (PlaceHere() is { } here) elements.AddRange(visits.At(here).Where(s => IsKept(s) && IsExclusive(s.Element)).Select(s => (s.Id, s.Element)));
        return elements.Where(e => consent.IsChosenByHand(e.Id) && !packs.Any(p => p.Shares.Any(s => s.Id == e.Id))).Select(e => e.Element);
    }

    private void RenewDecorChoice(Guid? decorId)
    {
        uint territory = OutdoorTerritory;
        lock (_lock) _chosenDecor = (decorId, territory);
        if (!stages.ShowsSeveral) _decorChoice.Renew();
    }

    private bool IsExclusive(PlaceElement element) => element != PlaceElement.Decor || !stages.ShowsSeveral;

    private void MarkReplaced(HashSet<PlaceElement> elements, IEnumerable<Guid> chosen)
    {
        var replaced = KeptHere(elements).Except(chosen).ToList();
        lock (_lock) _replaced.UnionWith(replaced);
        ForgetReplacedAway();
    }

    private void ForgetReplacedAway()
    {
        LocationInfo? here;
        lock (_lock) here = _replaced.Count > 0 ? _here : null;
        if (here is not { } location || !OutdoorAreas.IsResidential(location) || PlaceKey.From(location) is not { } key) return;

        var packs = ListedAt(key);
        lock (_lock) _replaced.RemoveWhere(id => IsFarAway(Array.Find(packs, p => p.Shares.Any(s => s.Id == id))?.Shares.Select(s => s.Id) ?? [id]));
    }

    private List<Guid> KeptHere(HashSet<PlaceElement> elements)
    {
        List<Guid> kept = [];
        if (elements.Contains(PlaceElement.Decor) && !stages.ShowsSeveral)
        {
            kept.AddRange(stages.AppliedStages.Where(a => a.Visible).Select(a => a.ShareId));
            if (consent.AcceptedDecorAt((int)OutdoorTerritory) is { } decor) kept.Add(decor);
        }
        if (PlaceHere() is { } here)
            kept.AddRange(visits.At(here).Where(s => elements.Contains(s.Element) && IsExclusive(s.Element) && IsKept(s)).Select(s => s.Id));
        return kept;
    }

    public bool IsOn(VisitShare share) => IsKept(share) && !consent.IsQuiet(share.Id);

    private bool IsKept(VisitShare share) => visits.IsShown(share) || consent.IsAccepted(share.Id, share.ModifiedUtc);

    private bool Answer(ArrivalOffer offer, bool accepted = false)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_current, offer)) return false;
            List<Guid> places = [.. offer.Packs.SelectMany(p => p.Pack.Shares).Select(s => s.Id)];
            _answeredFrom.AddRange(_range.Around(places));
            _answeredPlaces.UnionWith(places.Where(id => !_range.IsTracked(id)));
            _answered.UnionWith(offer.Nearby.Except(DecorsHeld()));
            _answered.UnionWith(offer.Ids);
            if (accepted)
            {
                _answered.ExceptWith(offer.Ids);
                _replaced.ExceptWith(offer.Ids);
            }
            _current = null;
            return true;
        }
    }

    private bool IsSettled(DecorCatalogEntryDto decor)
        => !DecorsHeld().Contains(decor.Id)
            && (_answeredFrom.Exists(from => _range.IsSameSpot(from, AnchorOf(decor))) || _range.IsSameSpot(_answeredPlaces, AnchorOf(decor)));

    private HashSet<Guid> DecorsHeld()
    {
        return [.. _decorsAccepted, .. consent.AcceptedDecorsAt((int)OutdoorTerritory)];
    }

    private void OnEntered(LocationInfo location)
    {
        lock (_lock)
        {
            _here = location;
            _enteredAt = Environment.TickCount64;
            _answered.Clear();
            _replaced.Clear();
            _answeredFrom.Clear();
            _answeredPlaces.Clear();
            _decorsAccepted.Clear();
            _hiddenFrom = null;
            _decorsHere = [];
            _current = null;
            _unreached.Clear();
            _failedReadings = 0;
        }
        Unlist(PlaceElement.Furniture, PlaceElement.Npc);
        if (OutdoorAreas.IsResidential(location)) _range.Enter(ArrivalReach.Residential, HousingGroundService.GroundOf(dalamudUtil, location.TerritoryId));
        else _range.Enter(ArrivalReach.Area);
        _evaluation.Cancel();
        ForgetReached();
        _stay.Renew();
    }

    private void OnSettled()
    {
        RefreshCatalog();
        Reconsider();
    }

    private void ForgetReached()
    {
        lock (_lock) consent.ForgetReached();
    }

    private void OnLeft()
    {
        lock (_lock)
        {
            _here = null;
            _decorsHere = [];
            _current = null;
        }
        _evaluation.Cancel();
        _stay.Cancel();
    }

    private void OnMoved(HousingPositionUpdateMessage message)
    {
        uint territory = OutdoorTerritory;
        if (territory == 0 || message.TerritoryId != territory) return;
        bool isCrossing = MoveTo(message.Position);
        lock (_lock)
        {
            bool isLeft = _current is { } offer && IsLeftBehind(offer);
            if (!isCrossing && !isLeft && (_hiddenFrom is not { } from || Vector3.Distance(from, message.Position) < LookAgainDistance)) return;
            _hiddenFrom = null;
            if (isLeft) _current = null;
        }
        Reconsider();
    }

    private bool MoveTo(Vector3 position)
    {
        bool isCrossing = _range.Move(position);
        if (isCrossing) ForgetReplacedAway();
        return isCrossing;
    }

    private bool IsLeftBehind(ArrivalOffer offer)
        => offer.FromCatalog ? offer.Ids.All(_range.IsGone) : offer.Packs.All(p => AreAll(p.Pack.Landmarks.Select(s => s.Id), _range.IsGone));

    private bool IsJustLeft(ArrivalOffer offer)
        => !IsLeftBehind(offer) && (offer.FromCatalog
            ? offer.Decors.All(d => _range.IsFar(d.Id) && _decorsHere.Any(here => here.Id == d.Id))
            : offer.Packs.All(p => IsFarAway(p.Pack.Landmarks.Select(s => s.Id))));

    public bool IsNearby(VisitPack pack)
    {
        var active = ActivePartOf(pack);
        if (active.Shares.Count > 0) return !IsWorthLocating(active, RulesAnywhere()) || NearPartOf(active).Shares.Count > 0;
        return !pack.Shares.Any(s => _range.IsTracked(s.Id)) || NearPartOf(pack).Shares.Count > 0;
    }

    private bool IsFarAway(IEnumerable<Guid> shareIds) => AreAll(shareIds, _range.IsFar);

    private bool AreAll(IEnumerable<Guid> shareIds, Predicate<Guid> condition)
    {
        var located = shareIds.Where(_range.IsLocated).ToList();
        return located.Count > 0 && located.TrueForAll(condition);
    }

    private void OnStagehandBack()
    {
        lock (_lock) _unreached.Clear();
        RefreshCatalog();
    }

    private void OnDecorsSwitched()
    {
        lock (_lock)
        {
            foreach (var decorId in _chosenWhileOff.Where(c => !IsTurnedOff(c.Value)).Select(c => c.Key).ToList()) _chosenWhileOff.Remove(decorId);
        }
    }

    private void OnStagehandLost()
    {
        lock (_lock)
        {
            _listed.Remove(PlaceElement.Decor);
            if (_current?.HasDecor == true) _current = null;
        }
        Reconsider();
    }

    private void OnDisconnected()
    {
        lock (_lock)
        {
            _decorsHere = [];
            _listed.Clear();
        }
        Withdraw();
        ForgetReached();
    }

    private void OnZoneSwitching()
    {
        Unlist(PlaceElement.Furniture, PlaceElement.Npc);
        Withdraw();
    }

    private void Unlist(params ReadOnlySpan<PlaceElement> elements)
    {
        lock (_lock)
        {
            foreach (var element in elements) _listed.Remove(element);
        }
    }

    private void OnListed(PlaceElement element)
    {
        if (!apiController.IsConnected) return;
        lock (_lock) _listed.Add(element);
        Reconsider();
    }

    private bool IsPlaceListed()
    {
        lock (_lock)
        {
            if (_here is not { } here || !_listed.Contains(PlaceElement.Npc)) return false;
            bool furniture = !configService.Current.DefaultDisableHousingMods && (!OutdoorAreas.IsOutdoor(here) || OutdoorAreas.IsResidential(here));
            return (!furniture || _listed.Contains(PlaceElement.Furniture)) && (!stages.IsStagehandAvailable || _listed.Contains(PlaceElement.Decor));
        }
    }

    private async Task WaitUntilReadyAsync(CancellationToken token)
    {
        await Task.Delay(GatherDelayMs, token).ConfigureAwait(false);
        long since = Environment.TickCount64;
        while (dalamudUtil.IsZoning || (!IsPlaceListed() && Environment.TickCount64 - since < ListingPatienceMs) || !await IsHereAsync().ConfigureAwait(false))
        {
            if (dalamudUtil.IsZoning) since = Environment.TickCount64;
            await Task.Delay(ReadinessRetryDelayMs, token).ConfigureAwait(false);
        }
    }

    private async Task<bool> WaitForPlaceAsync(CancellationToken token)
    {
        long since = Environment.TickCount64;
        while (dalamudUtil.IsAway || !await IsHereAsync().ConfigureAwait(false) || (IsPlaceUnknown() && Environment.TickCount64 - dalamudUtil.LastAwayTick < PlacePatienceMs))
        {
            if (Environment.TickCount64 - since >= LoadingPatienceMs) return false;
            await Task.Delay(ReadinessRetryDelayMs, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        return true;
    }

    private bool IsPlaceUnknown()
    {
        lock (_lock) return _here == null;
    }

    private async Task<bool> IsHereAsync()
    {
        var actual = PlaceKey.From(await dalamudUtil.GetMapDataAsync().ConfigureAwait(false));
        lock (_lock) return _here is not { } here || PlaceKey.From(here) == actual;
    }

    private void Withdraw()
    {
        _evaluation.Cancel();
        Volatile.Write(ref _current, null);
    }

    private async Task ListDecorsAsync(int delayMs)
    {
        uint territory = OutdoorTerritory;
        if (territory == 0 || (!configService.Current.ArrivalOffersFromCatalog && consent.AcceptedDecorAt((int)territory) == null)) return;

        var token = _stay.EnsureActive();
        await Task.Delay(delayMs, token).ConfigureAwait(false);
        await _catalogReader.ReadAsync(() => ReadDecorsAsync(territory, token), () => OutdoorTerritory == territory, token).ConfigureAwait(false);
    }

    private async Task<bool> ReadDecorsAsync(uint territory, CancellationToken token)
    {
        if (!apiController.IsConnected || !stages.IsStagehandAvailable || OutdoorTerritory != territory) return true;

        var listed = await catalog.ListAtAsync(territory, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (listed == null) return !apiController.IsConnected;
        if (PlaceHere() is not { } here) return true;
        var decors = listed.Where(here.Holds).ToList();
        var accepted = consent.AcceptedDecorsAt((int)territory);
        var kept = accepted.Where(id => decors.Any(d => d.Id == id && IsStillAccepted(d))).ToList();
        foreach (var id in accepted.Except(kept)) consent.ForgetDecorAt((int)territory, id);
        lock (_lock)
        {
            if (_here is not { } current || PlaceKey.From(current) != here) return true;
            _decorsAccepted.UnionWith(kept);
            foreach (var decor in decors) TrackDecor(decor);
            _decorsHere = decors;
        }
        logger.LogInformation("Décors du catalogue : {Listed} dans le quartier ou la zone, {Here} à cette adresse, {Kept} accepté(s)", listed.Count, decors.Count, kept.Count);
        Reconsider();
        return true;
    }

    private void TrackDecor(DecorCatalogEntryDto decor)
    {
        if (_spots.TryGetValue(decor.Id, out var known) && known.ModifiedUtc == DecorCatalogManager.ModifiedUtcOf(decor)) _range.Track(decor.Id, known.Points);
        else if (AnchorOf(decor) != Vector3.Zero) _range.Track(decor.Id, [AnchorOf(decor)]);
    }

    private static Vector3 AnchorOf(DecorCatalogEntryDto decor) => new(decor.AnchorX, decor.AnchorY, decor.AnchorZ);

    private async Task EvaluateAsync(int evaluation, CancellationToken token)
    {
        await WaitUntilReadyAsync(token).ConfigureAwait(false);
        LocationInfo? here;
        lock (_lock)
        {
            token.ThrowIfCancellationRequested();
            _isLooking = true;
            here = _here;
        }
        if (here is not { } location || PlaceKey.From(location) is not { } key) return;

        bool outdoor = OutdoorAreas.IsOutdoor(location);
        if (outdoor) await LookAroundAsync(isFirstLook: true).ConfigureAwait(false);
        ReachShownDecors(outdoor, token);
        if (!apiController.IsConnected) return;

        var choice = _decorChoice.Token;
        if (AcceptedDecorToShow() is { } accepted)
        {
            await ShowDecorAsync(accepted, notify: true, choice).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        bool located = !outdoor || await LocateAsync(key, token).ConfigureAwait(false);
        if (outdoor) await ShowKeptAsync(key, token).ConfigureAwait(false);
        bool isRead = await OfferAsync(location, key, outdoor, token).ConfigureAwait(false);
        EndGathering(evaluation);
        int failures = CountFailedReadings(located && isRead);
        bool decorDue = IsDecorDueAgain();
        if (failures == 0 && !decorDue) return;

        await Task.Delay(decorDue ? LocateRetryDelayMs : LocateRetryDelayMs << Math.Min(failures - 1, MaxRetryDoublings), token).ConfigureAwait(false);
        Reconsider();
    }

    private async Task LookAroundAsync(bool isFirstLook = false)
    {
        bool isCrossing = await dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false) is { } player && MoveTo(player.Position);
        TrackShownDecors();
        if (isCrossing && !isFirstLook) Reconsider();
    }

    private void ReachShownDecors(bool outdoor, CancellationToken token)
    {
        lock (_lock)
        {
            token.ThrowIfCancellationRequested();
            foreach (var shown in stages.AppliedStages.Where(a => a.Visible && (!outdoor || (!IsUnfinished(a) && _range.IsWithinReach(a.ShareId))))) consent.Reach(shown.ShareId);
        }
    }

    private static bool IsUnfinished(StageShareManager.AppliedStage decor) => decor is { Source: StageShareManager.AppliedStageSource.Location, MissingFiles: > 0 };

    private async Task ShowKeptAsync(PlaceKey here, CancellationToken token)
    {
        if (KeptSharesAt(here).Count == 0) return;
        while (!DecorNpcPolicy.IsSettled(Environment.TickCount64, dalamudUtil.LastAwayTick)) await Task.Delay(ReadinessRetryDelayMs, token).ConfigureAwait(false);
        await LookAroundAsync().ConfigureAwait(false);

        var kept = KeptSharesAt(here);
        var near = PacksNear(here, outdoor: true).SelectMany(p => p.Shares).Select(s => s.Id).ToHashSet();
        var reachable = kept.Where(s => near.Contains(s.Id) || _range.IsPlaceless(s.Id)).ToList();
        List<VisitShare> due = [];
        lock (_lock)
        {
            token.ThrowIfCancellationRequested();
            int room = DecorRoomBeside(HeldNearby());
            foreach (var group in reachable.GroupBy(s => IsExclusive(s.Element) ? s.Element.ToString() : s.PackKey, StringComparer.Ordinal))
            {
                var share = group.FirstOrDefault(visits.IsShown) ?? group.MaxBy(s => s.CreatedUtc)!;
                if (!visits.IsShown(share) && share.Element == PlaceElement.Decor && (stages.ShowsSeveral ? room-- <= 0 : stages.ShowsOthersDecor)) continue;
                if (consent.Reach(share.Id) && (!visits.IsShown(share) || stages.AppliedStages.Any(a => a.Visible && a.ShareId == share.Id && IsUnfinished(a)))) due.Add(share);
            }
        }
        logger.LogDebug("Lieux acceptés ici : {Kept} élément(s), {Near} à portée, {Due} à réafficher", kept.Count, reachable.Count, due.Count);
        await Task.WhenAll(due.Select(visits.ShowAsync)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    private List<VisitShare> KeptSharesAt(PlaceKey here)
        => [.. PacksAt(here).SelectMany(p => p.Shares).Where(s => s.Element != PlaceElement.Furniture && IsKept(s))];

    private int CountFailedReadings(bool isRead)
    {
        lock (_lock) return _failedReadings = isRead ? 0 : _failedReadings + 1;
    }

    private async Task<bool> OfferAsync(LocationInfo location, PlaceKey key, bool outdoor, CancellationToken token)
    {
        var packs = PacksNear(key, outdoor);
        var plan = PlanFor(packs);
        bool isUnread = plan.Automatic.Count > 0;
        if (isUnread)
        {
            var readable = await ReadablePartOfAsync(plan.Automatic, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!IdsOf(PlanFor(PacksNear(key, outdoor)).Automatic).SetEquals(IdsOf(plan.Automatic)))
            {
                Reconsider();
                return true;
            }
            if (readable.Count > 0)
            {
                lock (_lock) _current = null;
                await ShowPacksAsync(readable, automatic: true).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Reconsider();
                return true;
            }
        }

        var config = configService.Current;
        var decors = config.ArrivalOffersFromCatalog ? DecorsToOffer() : [];
        List<ArrivalPack> ask;
        List<Guid> nearby = [.. packs.SelectMany(p => p.Shares).Where(s => !IsKept(s)).Select(s => s.Id), .. decors.Where(d => !consent.AcceptedDecorsAt(d.Territory).Contains(d.Id)).Select(d => d.Id)];
        lock (_lock)
        {
            token.ThrowIfCancellationRequested();
            ask = [.. plan.Ask.Where(p => p.Shares.Any(s => !IsAnswered(s.Id)))];
            decors.RemoveAll(d => IsAnswered(d.Id) || IsSettled(d));
        }
        if (ask.Count > 0)
        {
            await ProposePacksAsync(new ArrivalOffer(ask, [], outdoor) { Nearby = nearby }, token).ConfigureAwait(false);
            return !isUnread;
        }

        bool occupied = stages.ShowsSeveral ? LeavesNoRoom(packs, decors) : (consent.AcceptedDecorAt((int)location.TerritoryId) is { } kept && !_range.IsFar(kept)) || stages.AppliedStages.Any(a => a.Visible && !stages.IsOwnHere(a) && !_range.IsFar(a.ShareId))
            || packs.Any(p => p.Shares.Any(IsKept));
        LogDecors(decors, occupied);
        if (occupied) decors = [];
        Propose(decors.Count == 0 ? null : new ArrivalOffer([], decors, outdoor)
        {
            OwnerName = decors.Count == 1 ? NameOf(decors[0].OwnerUid, decors[0].OwnerAlias) : string.Empty,
            Bytes = decors.Count == 1 && decors[0].TotalBytes > 0 ? decors[0].TotalBytes : null,
            Nearby = nearby,
        }, token);
        return !isUnread;
    }

    private ArrivalPlan PlanFor(IReadOnlyList<VisitPack> packs) => ArrivalPolicy.Plan(packs, RulesHere(packs), consent, visits.IsShown);

    private ArrivalRules RulesAnywhere()
        => new(uid => pairManager.GetPairByUID(uid) != null, configService.Current.ArrivalOfferMode, configService.Current.ArrivalOffersFromOthers) { Preferred = switches.PreferredIn };

    private bool IsWorthLocating(VisitPack pack, ArrivalRules rules) => ArrivalPolicy.ModeFor(pack, rules, consent) != ArrivalOfferMode.Never || pack.Shares.Any(IsKept);

    private ArrivalRules RulesHere(IReadOnlyList<VisitPack> packs)
    {
        HashSet<PlaceElement> occupied = [], askBefore = [];
        if (visits.ShowsFurnitureOf(apiController.UID)) occupied.Add(PlaceElement.Furniture);
        int room = stages.ShowsSeveral ? Math.Max(0, DecorRoomBeside(DecorsKeptNearby(packs))) : 0;
        if (stages.ShowsSeveral && room == 0) occupied.Add(PlaceElement.Decor);
        if (!stages.ShowsSeveral && consent.AcceptedDecorAt((int)OutdoorTerritory) is { } kept && !_range.IsFar(kept)) occupied.Add(PlaceElement.Decor);
        foreach (var shown in stages.ShowsSeveral ? [] : visits.UnlistedDecorsShown(apiController.UID))
        {
            if (!_range.IsFar(shown.ShareId)) occupied.Add(PlaceElement.Decor);
            else if (string.Equals(shown.OwnerUid, apiController.UID, StringComparison.Ordinal)) askBefore.Add(PlaceElement.Decor);
        }
        askBefore.UnionWith(ChosenByHandAwayFrom(packs));
        long enteredAt;
        lock (_lock) enteredAt = _enteredAt;
        var hidden = packs.SelectMany(p => HiddenIn(p, enteredAt));
        return RulesAnywhere() with
        {
            Occupied = occupied,
            DecorRoom = room,
            AskBefore = askBefore,
            Refused = new HashSet<Guid>(packs.SelectMany(RefusedIn).Concat(hidden).Concat(DoubledIn(packs))),
        };
    }

    private int DecorRoomBeside(HashSet<Guid> held) => stages.MaxShown - held.Count;

    private HashSet<Guid> HeldNearby() => [.. stages.AppliedStages.Where(a => a.Visible && !stages.IsOwnHere(a) && !_range.IsFar(a.ShareId)).Select(a => a.ShareId)];

    private HashSet<Guid> DecorsKeptNearby(IReadOnlyList<VisitPack> packs)
        => [.. HeldNearby(), .. consent.AcceptedDecorsAt((int)OutdoorTerritory).Where(id => !_range.IsFar(id)), .. packs.SelectMany(p => p.Shares).Where(s => s.Element == PlaceElement.Decor && IsKept(s)).Select(s => s.Id)];

    private IEnumerable<Guid> DoubledIn(IReadOnlyList<VisitPack> packs)
    {
        if (!stages.ShowsSeveral) return [];
        var owners = stages.AppliedStages.Where(a => a is { Visible: true, Source: StageShareManager.AppliedStageSource.Catalog } && !_range.IsFar(a.ShareId)).ToLookup(a => a.OwnerUid, a => StageSpots.CenterOf(a.Spots), StringComparer.Ordinal);
        return packs.SelectMany(p => p.Shares).Where(s => s.Element == PlaceElement.Decor && owners[s.OwnerUid].Any(c => DecorLimitPolicy.AreTogether(c, _range.CenterOf(s.Id)))).Select(s => s.Id);
    }

    private bool LeavesNoRoom(IReadOnlyList<VisitPack> packs, List<DecorCatalogEntryDto> decors)
    {
        var kept = DecorsKeptNearby(packs);
        if (DecorRoomBeside(kept) <= 0) return true;

        var owners = packs.SelectMany(p => p.Shares).Where(s => kept.Contains(s.Id)).ToLookup(s => s.OwnerUid, s => _range.CenterOf(s.Id), StringComparer.Ordinal);
        bool isResidential = PlaceHere() is { IsResidential: true };
        decors.RemoveAll(d => kept.Contains(d.Id) || owners[d.OwnerUid].Any(c => DecorLimitPolicy.AreTogether(c, _range.CenterOf(d.Id))) || (isResidential && _range.IsSameSpot(kept, AnchorOf(d))));
        return false;
    }

    private IEnumerable<Guid> RefusedIn(VisitPack pack)
    {
        List<Guid> ids = [.. pack.Shares.Select(s => s.Id)];
        bool isWhole = IsOfferedWhole(pack);
        var reached = new Dictionary<IReadOnlyList<Vector3>, IReadOnlySet<Guid>>();
        return ids.Where(id => consent.IsPackQuiet(pack, id, from => isWhole || ReachedFrom(from).Contains(id)));

        IReadOnlySet<Guid> ReachedFrom(IReadOnlyList<Vector3> from)
        {
            if (!reached.TryGetValue(from, out var known)) reached[from] = known = _range.ReachedFrom(from, ids);
            return known;
        }
    }

    private IEnumerable<Guid> HiddenIn(VisitPack pack, long enteredAt)
    {
        var elements = pack.Shares.Where(s => consent.IsDeclinedSince(s.Id, enteredAt)).Select(s => s.Element).ToHashSet();
        return pack.Shares.Where(s => elements.Contains(s.Element) && !consent.WasAccepted(s.Id)).Select(s => s.Id);
    }

    private static bool IsOfferedWhole(VisitPack pack) => pack.Latest(PlaceElement.Furniture) != null;

    private DecorCatalogEntryDto? AcceptedDecorToShow()
    {
        if (Volatile.Read(ref _decorsBeingShown) > 0 || !stages.IsStagehandAvailable) return null;
        IReadOnlyList<DecorCatalogEntryDto> decors;
        HashSet<Guid> unreached;
        lock (_lock)
        {
            decors = _decorsHere;
            unreached = [.. _unreached.Where(f => f.Value.Connection == Volatile.Read(ref _connections)
                && (f.Value.Attempts >= MaxDecorReadings || Environment.TickCount64 - f.Value.At < LocateRetryDelayMs)).Select(f => f.Key)];
        }
        return decors.FirstOrDefault(d => !unreached.Contains(d.Id) && IsStillAccepted(d) && IsDecorDueHere(d.Id)
            && !stages.AppliedStages.Any(a => a.Visible && a.ShareId == d.Id && a.MissingFiles == 0));
    }

    private bool IsDecorDueHere(Guid decorId) => consent.IsReached(decorId) || _range.IsWithinReach(decorId);

    private bool IsDecorDueAgain()
    {
        if (!stages.IsStagehandAvailable) return false;
        var due = consent.AcceptedDecorsAt((int)OutdoorTerritory).Where(IsDecorDueHere).ToList();
        lock (_lock)
        {
            return due.Exists(id => _unreached.TryGetValue(id, out var failed) && failed.Attempts < MaxDecorReadings
                && failed.Connection == Volatile.Read(ref _connections) && _decorsHere.Any(d => d.Id == id));
        }
    }

    private int CountUnreached(Guid decorId, int connection)
    {
        lock (_lock)
        {
            int attempts = _unreached.TryGetValue(decorId, out var failed) && failed.Connection == connection ? failed.Attempts + 1 : 1;
            _unreached[decorId] = (connection, attempts, Environment.TickCount64);
            return attempts;
        }
    }

    private bool IsStillAccepted(DecorCatalogEntryDto decor)
        => consent.IsDecorAccepted(decor.Territory, decor.Id, DecorCatalogManager.ModifiedUtcOf(decor)) && (decor.IsOwner || !IsTurnedOff(decor.OwnerUid) || IsChosenWhileOff(decor.Id));

    private bool IsChosenWhileOff(Guid decorId)
    {
        lock (_lock) return _chosenWhileOff.ContainsKey(decorId);
    }

    private void RememberWhileOff(Guid decorId, string? ownerUid)
    {
        lock (_lock)
        {
            if (IsTurnedOff(ownerUid)) _chosenWhileOff[decorId] = ownerUid ?? string.Empty;
            else _chosenWhileOff.Remove(decorId);
        }
    }

    private bool IsTurnedOff(string? ownerUid)
    {
        var config = configService.Current;
        return config.PairSyncOverrides.GetValueOrDefault(ownerUid ?? string.Empty)?.DisableStages ?? config.DefaultDisableStages;
    }

    private bool IsAnswered(Guid shareId) => _answered.Contains(shareId) || _replaced.Contains(shareId) || consent.IsDeclinedSince(shareId, _enteredAt);

    private static HashSet<Guid> IdsOf(IReadOnlyList<ArrivalPack> packs) => [.. packs.SelectMany(p => p.Shares).Select(s => s.Id)];

    private void LogDecors(List<DecorCatalogEntryDto> offered, bool isOccupied)
    {
        IReadOnlyList<DecorCatalogEntryDto> here;
        lock (_lock) here = _decorsHere;
        var position = _range.Position;
        foreach (var decor in here.OrderBy(d => position is { } from ? Vector3.Distance(from, AnchorOf(d)) : 0f).Take(MaxDecorsLogged))
        {
            bool isAnswered, isSettled;
            lock (_lock) (isAnswered, isSettled) = (IsAnswered(decor.Id), IsSettled(decor));
            logger.LogInformation("Décor {Id} à {Distance:0} m : proposé {Offered}, dans sa zone {Near}, le sien {Own}, en pause {Quiet}, auteur coupé {Off}, déjà répondu {Answered}, endroit déjà vu {Settled}, place prise {Occupied}",
                decor.Id, position is { } at ? Vector3.Distance(at, AnchorOf(decor)) : -1f, !isOccupied && offered.Contains(decor), _range.IsNear(decor.Id), decor.IsOwner,
                consent.IsQuiet(decor.Id), IsTurnedOff(decor.OwnerUid), isAnswered, isSettled, isOccupied);
        }
    }

    private async Task ProposePacksAsync(ArrivalOffer offer, CancellationToken token)
    {
        if (!offer.IsSingle)
        {
            Propose(offer, token);
            return;
        }

        var pack = offer.Packs[0].Pack;
        offer = offer with { OwnerName = NameOf(pack.OwnerUid, pack.OwnerAlias) };
        var absent = offer.Packs.SelectMany(p => p.Shares).Where(s => !visits.IsShown(s)).ToList();
        var measure = MeasureAsync(offer.Packs, token);
        if (await Task.WhenAny(measure, Task.Delay(SizePatienceMs, token)).ConfigureAwait(false) != measure) Propose(offer, token);
        long? bytes = await measure.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (absent.Exists(visits.IsShown)) Reconsider();
        else Propose(offer with { Bytes = bytes }, token);
    }

    private void Propose(ArrivalOffer? offer, CancellationToken token)
    {
        bool isOutdated;
        lock (_lock)
        {
            if (token.IsCancellationRequested || (offer != null && offer.Ids.All(IsAnswered))) return;
            if (offer == null && _current is { } left && IsJustLeft(left)) return;
            isOutdated = offer?.Ids.Any(consent.IsQuiet) == true;
            _current = isOutdated ? null : offer;
        }
        if (isOutdated) Reconsider();
    }

    private async Task<bool> LocateAsync(PlaceKey here, CancellationToken token)
    {
        await LookAroundAsync().ConfigureAwait(false);

        bool complete = true;
        int immediate = MaxImmediateReadings;
        var packs = ListedAt(here);
        var rules = RulesHere(PacksAt(here));
        var shares = packs.Where(p => IsWorthLocating(p, rules)).SelectMany(p => p.Shares).Where(s => IsUsable(s.Element));
        var familiar = packs.Where(p => rules.IsTrusted(p.OwnerUid) || consent.HasAcceptedPack(p.ConsentKey)).SelectMany(p => p.Shares).Select(s => s.Id).ToHashSet();
        foreach (var share in shares.OrderByDescending(IsKept).ThenByDescending(s => familiar.Contains(s.Id)).ThenByDescending(s => s.CreatedUtc).Take(MaxLocatedShares).ToList())
        {
            token.ThrowIfCancellationRequested();
            if (!_spots.TryGetValue(share.Id, out var known) || known.ModifiedUtc != share.ModifiedUtc)
            {
                var points = await visits.LocateAsync(share, token).ConfigureAwait(false);
                while (points == null && known.Points != null && immediate-- > 0)
                {
                    await Task.Delay(LocateAgainDelayMs, token).ConfigureAwait(false);
                    points = await visits.LocateAsync(share, token).ConfigureAwait(false);
                }
                if (points != null) _spots[share.Id] = known = (share.ModifiedUtc, points);
                else complete = false;
            }
            token.ThrowIfCancellationRequested();
            if (known.Points != null) _range.Track(share.Id, known.Points);
        }
        return complete;
    }

    private bool IsOutdated(VisitShare share) => _spots.TryGetValue(share.Id, out var known) && known.ModifiedUtc != share.ModifiedUtc;

    private void TrackShownDecors()
    {
        foreach (var shown in stages.AppliedStages.Where(a => a.Spots.Count > 0))
        {
            if (!_spots.TryGetValue(shown.ShareId, out var known) || known.ModifiedUtc < shown.ModifiedUtc) _spots[shown.ShareId] = (shown.ModifiedUtc, shown.Spots);
            _range.Track(shown.ShareId, shown.Spots);
        }
    }

    private VisitPack[] PacksNear(PlaceKey here, bool outdoor)
        => outdoor ? [.. PacksAt(here).Select(NearPartOf).Where(p => p.Shares.Count > 0)] : PacksAt(here);

    private VisitPack NearPartOf(VisitPack pack)
    {
        var near = _range.NearTogether(pack.Landmarks.Select(s => s.Id));
        bool isNear = pack.Landmarks.Any(s => near.Contains(s.Id) && !IsOutdated(s));
        if (IsOfferedWhole(pack) && (isNear || pack.Landmarks.All(s => _range.IsPlaceless(s.Id)))) return pack;
        if (!isNear || IsOfferedWhole(pack)) return pack.Only(_ => false);
        var found = pack.Landmarks.Where(s => near.Contains(s.Id)).Select(s => s.Element).ToHashSet();
        return pack.Only(IsAround, IsAround);

        bool IsAround(VisitShare share) => near.Contains(share.Id) || (!found.Contains(share.Element) && (!_range.IsTracked(share.Id) || IsOutdated(share)));
    }

    private VisitPack[] ListedAt(PlaceKey here)
    {
        var packs = new VisitPacks();
        packs.Update(visits.At(here).Where(s => s.OwnerUid.Length > 0 && !string.Equals(s.OwnerUid, apiController.UID, StringComparison.Ordinal)), Environment.TickCount64);
        return [.. packs.All];
    }

    private VisitPack[] PacksAt(PlaceKey here) => [.. ListedAt(here).Select(ActivePartOf).Where(p => p.Shares.Count > 0)];

    private VisitPack ActivePartOf(VisitPack pack)
    {
        var active = pack.Elements.Where(e => IsUsable(e) && !IsSwitchedOff(pack, e)).ToHashSet();
        return pack.Only(s => active.Contains(s.Element), s => IsUsable(s.Element));
    }

    private bool IsUsable(PlaceElement element) => element != PlaceElement.Decor || stages.IsStagehandAvailable;

    private bool IsSwitchedOff(VisitPack pack, PlaceElement element) => switches.IsOff(pack, VisitSwitches.Of(element));

    private List<DecorCatalogEntryDto> DecorsToOffer()
    {
        if (!stages.IsStagehandAvailable) return [];
        IReadOnlyList<DecorCatalogEntryDto> decors;
        lock (_lock) decors = _decorsHere;
        return [.. decors.Where(d => !d.IsOwner && d.StageFormatVersion <= StageShareManager.SupportedFormatVersion && !consent.IsQuiet(d.Id)
            && !IsTurnedOff(d.OwnerUid) && _range.IsNear(d.Id))];
    }

    private async Task<long?> MeasureAsync(IReadOnlyList<ArrivalPack> packs, CancellationToken token)
    {
        Dictionary<string, long> missing = new(StringComparer.Ordinal);
        foreach (var share in packs.SelectMany(p => p.Shares))
        {
            if (await visits.MeasureAsync(share, token).ConfigureAwait(false) is not { } sizes) return null;
            foreach (var (hash, size) in sizes) missing[hash] = size;
        }
        return missing.Values.Sum();
    }

    private async Task<IReadOnlyList<ArrivalPack>> ReadablePartOfAsync(IReadOnlyList<ArrivalPack> packs, CancellationToken token)
    {
        HashSet<Guid> readable = [];
        foreach (var share in packs.SelectMany(p => p.Shares))
        {
            if (await visits.IsReadableAsync(share, token).ConfigureAwait(false)) readable.Add(share.Id);
        }
        return [.. packs.Select(p => p with { Shares = [.. p.Shares.Where(s => readable.Contains(s.Id))] }).Where(p => p.Shares.Count > 0)];
    }

    private async Task ShowPacksAsync(IReadOnlyList<ArrivalPack> packs, bool automatic)
    {
        var shares = packs.SelectMany(p => p.Shares).ToList();
        MarkReplaced(shares.Select(s => s.Element).ToHashSet(), shares.Select(s => s.Id));
        foreach (var pack in packs)
        {
            if (automatic) consent.AcceptPack(pack.Pack, pack.Shares, automatic: true);
            else AcceptPack(pack.Pack, pack.Shares);
        }

        logger.LogInformation("Affichage à l'arrivée : {Count} élément(s)", shares.Count);
        await Task.WhenAll(shares.Select(visits.ShowAsync)).ConfigureAwait(false);
        NotifyFailure(shares.Select(s => visits.ErrorOf(s.Element)));
    }

    private async Task ShowDecorAsync(DecorCatalogEntryDto decor, bool notify, CancellationToken choice)
    {
        logger.LogInformation("Affichage du décor {Id} du catalogue", decor.Id);
        bool remember = decor.Territory > 0 && PlaceHere() is { } here && here.Holds(decor);
        int connection = Volatile.Read(ref _connections);
        bool isSettled;
        if (remember)
        {
            consent.AcceptDecor(decor.Territory, decor.Id, DecorCatalogManager.ModifiedUtcOf(decor), keepOthers: stages.ShowsSeveral);
            consent.Reach(decor.Id);
            lock (_lock) _decorsAccepted.Add(decor.Id);
        }
        Interlocked.Increment(ref _decorsBeingShown);
        try
        {
            isSettled = await catalog.DisplayHereAsync(decor, remember, choice).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _decorsBeingShown);
        }
        if (choice.IsCancellationRequested)
        {
            if (remember && IsReplaced(decor)) consent.Release(decor.Id);
            return;
        }
        string? error = catalog.LastError;
        if (string.IsNullOrEmpty(error))
        {
            OnDecorShown(decor.Id, connection);
            return;
        }
        if (remember && !isSettled)
        {
            int attempts = CountUnreached(decor.Id, connection);
            if (IsListed(decor.Id)) Reconsider();
            else RefreshCatalog();
            if (attempts > 1) return;
        }
        else
        {
            consent.Release(decor.Id);
            lock (_lock) _answered.Add(decor.Id);
        }
        if (notify) NotifyFailure([error]);
    }

    private bool IsReplaced(DecorCatalogEntryDto decor)
    {
        lock (_lock) return _chosenDecor.Territory == decor.Territory && _chosenDecor.Id != decor.Id;
    }

    private bool IsListed(Guid decorId)
    {
        lock (_lock) return _decorsHere.Any(d => d.Id == decorId);
    }

    private void OnDecorShown(Guid decorId, int connection)
    {
        if (stages.AppliedStages.FirstOrDefault(a => a.Visible && a.ShareId == decorId) is not { } shown) return;
        if (shown.MissingFiles > 0) CountUnreached(decorId, connection);
        else lock (_lock) _unreached.Remove(decorId);
        ReleaseKeptDecor(decorId);
        if (!stages.ShowsSeveral && PlaceHere() is { } here) consent.ReleaseStagesAt(here, decorId);
        if (OutdoorTerritory == 0) return;
        TrackShownDecors();
        if (shown.MissingFiles > 0 && !IsListed(decorId)) RefreshCatalog();
        Reconsider();
    }

    private void ReleaseKeptDecor(Guid shownId)
    {
        if (!stages.ShowsSeveral && consent.AcceptedDecorAt((int)OutdoorTerritory) is { } kept && kept != shownId) consent.Release(kept);
    }

    private void NotifyFailure(IEnumerable<string?> errors)
    {
        if (errors.FirstOrDefault(e => !string.IsNullOrEmpty(e)) is not { } error) return;
        mediator.Publish(new NotificationMessage(Loc.Get("Arrival.Failed.Title"), error, NotificationType.Warning));
    }

    private string NameOf(string? uid, string? alias)
    {
        if (pairManager.GetPairByUID(uid ?? string.Empty)?.GetNoteOrName() is { Length: > 0 } known) return known;
        return string.IsNullOrWhiteSpace(alias) ? uid ?? string.Empty : alias;
    }

    private void Fire(Func<Task> operation, string what) => _ = Task.Run(async () =>
    {
        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LogTrace("{What} : annulé", what);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{What} : échec", what);
        }
    });
}
