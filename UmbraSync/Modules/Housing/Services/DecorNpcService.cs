using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UmbraSync.MareConfiguration;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.WebAPI.SignalR;

namespace UmbraSync.Modules.Housing.Services;

public sealed class DecorNpcService : DisposableMediatorSubscriberBase, IHostedService
{
    private const int RecheckDelayMs = 500;
    private const int ErrorDelayMs = 5000;
    private const int MaxInterruptions = 3;
    private const int StopTimeoutMs = 2000;
    private const int PlaceKnown = 0;
    private const int PlaceToCheck = 1;
    private const int PlaceLost = 2;

    private readonly HousingNpcScenarioService _scenarioService;
    private readonly StageShareManager _stageShares;
    private readonly DecorNpcStore _store;
    private readonly NpcSceneFileResolver _sceneFiles;
    private readonly HousingLoadTracker _loadTracker;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ApiController _apiController;
    private readonly UmbraConfigService _configService;
    private readonly ArrivalConsent _consent;
    private readonly VisitSwitches _switches;

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly HousingVisitScope _lifetime = new();
    private readonly HashSet<Guid> _hidden = [];
    private Task _loop = Task.CompletedTask;
    private int _signaled;

    private int _placeState = PlaceLost;
    private int _localStagesDirty = 1;
    private long _lastTransition;
    private long _checkedAwayTick;
    private DecorPlace? _place;
    private HashSet<string> _visibleSources = new(StringComparer.OrdinalIgnoreCase);

    private DecorNpcScene? _edited;
    private string _editedTitle = string.Empty;
    private int _editVersion;

    private readonly Dictionary<Guid, TrackedDecor> _tracked = [];
    private volatile IReadOnlyList<DecorNpcState> _states = [];

    private sealed class TrackedDecor
    {
        public DecodedDecor? Decoded { get; set; }
        public DecorNpcInputs LastInputs { get; set; }
        public DecorLoad? Load { get; set; }
        public PlacedDecor? Placed { get; set; }
        public int Interruptions { get; set; }
        public DecorNpcState State { get; set; } = DecorNpcState.None;
    }

    private sealed record DecodedDecor(ShownStageNpcs Shown, StageNpcDecodeResult? Content)
    {
        public int Expected => Content == null ? 0 : Content.Entries.Count + Content.Rejected;
        public long ModBytes => Content?.ModBytes ?? 0;
        public bool Readable => Content is { } content && (content.Entries.Count > 0 || content.Rejected == 0);
    }

    private sealed record PlacedDecor(ShownStageNpcs Shown, DecorNpcState State);

    private sealed class DecorLoad(ShownStageNpcs shown, DecodedDecor decoded)
    {
        public ShownStageNpcs Shown { get; } = shown;
        public DecodedDecor Decoded { get; } = decoded;
        public NpcGroupKey Key { get; } = NpcGroupKey.ForDecor(shown.ShareId);
        public HousingVisitScope Scope { get; } = new();
    }

    public DecorNpcService(ILogger<DecorNpcService> logger, MareMediator mediator, HousingNpcScenarioService scenarioService,
        StageShareManager stageShares, DecorNpcStore store, NpcSceneFileResolver sceneFiles, HousingLoads loads,
        DalamudUtilService dalamudUtil, ApiController apiController, UmbraConfigService configService, ArrivalConsent consent, VisitSwitches switches)
        : base(logger, mediator)
    {
        _scenarioService = scenarioService;
        _stageShares = stageShares;
        _store = store;
        _sceneFiles = sceneFiles;
        _loadTracker = loads.Decor;
        _dalamudUtil = dalamudUtil;
        _apiController = apiController;
        _configService = configService;
        _consent = consent;
        _switches = switches;

        Mediator.Subscribe<StageNpcsChangedMessage>(this, _ => OnShownNpcsChanged());
        Mediator.Subscribe<StagehandLocationChangedMessage>(this, _ => OnPlaceChanged());
        Mediator.Subscribe<StagehandAvailabilityChangedMessage>(this, _ => OnPlaceChanged());
        Mediator.Subscribe<StagehandLocalStagesChangedMessage>(this, _ => OnLocalStagesChanged());
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => OnZoneSwitchStart());
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ => OnTransition());
        Mediator.Subscribe<DalamudLoginMessage>(this, _ => OnTransition());
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => OnTransition());
        Mediator.Subscribe<HousingPlotEnteredMessage>(this, _ => OnPlaceChanged());
        Mediator.Subscribe<HousingPlotLeftMessage>(this, _ => OnPlaceChanged());
        Mediator.Subscribe<InstanceOrDutyStartMessage>(this, _ => OnDutyStart());
        Mediator.Subscribe<InstanceOrDutyEndMessage>(this, _ => Signal());
        Mediator.Subscribe<HousingScenarioSyncPreferenceChangedMessage>(this, _ => Signal());
        Mediator.Subscribe<StageSyncPreferenceChangedMessage>(this, _ => Signal());
        Mediator.Subscribe<DecorPreviewRequestedMessage>(this, _ => Signal());
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => CheckInputs());
    }

    public bool IsLoading => _states.Any(s => s.Status == DecorNpcStatus.Loading);

    public DecorNpcState StateOf(Guid shareId) => StateOf([shareId]);

    public DecorNpcState StateOf(IEnumerable<Guid> shareIds)
    {
        var states = _states;
        return states.Count == 0 ? DecorNpcState.None : states.FirstOrDefault(s => s.HasNpcs && shareIds.Contains(s.ShareId)) ?? DecorNpcState.None;
    }

    public HousingNpcScenario? EditedScene
    {
        get
        {
            lock (_lock) return _edited?.Scene;
        }
    }

    public string? EditedSourceFile
    {
        get
        {
            lock (_lock) return _edited?.SourceFile;
        }
    }

    public string EditedTitle
    {
        get
        {
            lock (_lock) return _editedTitle;
        }
    }

    public bool IsEditedSceneHere
    {
        get
        {
            lock (_lock)
            {
                return _edited is { } edited && _place is { } place
                    && (edited.Scene.Entries.Count == 0 || DecorNpcPolicy.IsSamePlace(edited.Scene, place));
            }
        }
    }

    public int CountForSource(string sourceFile) => _store.FindBySource(sourceFile)?.Scene.Entries.Count ?? 0;

    public void SetHidden(Guid shareId, bool hidden)
    {
        lock (_lock)
        {
            if (hidden) _hidden.Add(shareId);
            else _hidden.Remove(shareId);
        }
        if (hidden) CancelLoad(load => load.Shown.ShareId == shareId);
        else if (_stageShares.ShownNpcs.FirstOrDefault(s => s.ShareId == shareId) is { } shown) _switches.TurnOn(shown.SwitchKeys, VisitSwitch.DecorNpc);
        Signal();
    }

    public void Reveal(IEnumerable<Guid> shareIds)
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (var shareId in shareIds) changed |= _hidden.Remove(shareId);
        }
        if (changed) Signal();
    }

    public async Task BeginEditAsync(string sourceFile, string title)
    {
        int version;
        bool replaced;
        lock (_lock)
        {
            version = Interlocked.Increment(ref _editVersion);
            replaced = _edited != null && !string.Equals(_edited.SourceFile, sourceFile, StringComparison.OrdinalIgnoreCase);
            if (replaced)
            {
                _edited = null;
                _editedTitle = string.Empty;
            }
        }
        if (replaced) Signal();

        var place = await _scenarioService.GetDecorPlaceAsync().ConfigureAwait(false);
        var scene = await Task.Run(() =>
        {
            var found = _store.GetOrCreate(sourceFile, place?.TerritoryId ?? 0, title);
            if (place is { } here) _scenarioService.AnchorEmptyDecorScene(found.Scene, here);
            return found;
        }).ConfigureAwait(false);

        lock (_lock)
        {
            if (version != Volatile.Read(ref _editVersion)) return;
            _edited = scene;
            _editedTitle = string.IsNullOrWhiteSpace(title) ? scene.Scene.Title : title;
            if (place != null) _place = place;
        }
        Signal();
    }

    public async Task EndEditAsync()
    {
        string? sceneId;
        lock (_lock)
        {
            Interlocked.Increment(ref _editVersion);
            sceneId = _edited?.Scene.Id;
            _edited = null;
            _editedTitle = string.Empty;
        }
        Signal();
        if (sceneId != null) await Task.Run(() => _scenarioService.PersistScene(sceneId, changed: false)).ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var token = _lifetime.Token;
        _switches.Changed += OnSwitched;
        _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        Signal();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _switches.Changed -= OnSwitched;
        _lifetime.Stop();
        CancelLoad(_ => true);
        try
        {
            await _loop.WaitAsync(TimeSpan.FromMilliseconds(StopTimeoutMs), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Arrêt du suivi des PNJ de décor incomplet");
        }
    }

    private void OnShownNpcsChanged()
    {
        var shown = _stageShares.ShownNpcs;
        CancelLoad(load => !shown.Any(s => IsSameContent(load.Shown, s)));
        Signal();
    }

    private void OnPlaceChanged()
    {
        Volatile.Write(ref _placeState, PlaceLost);
        Volatile.Write(ref _localStagesDirty, 1);
        Signal();
    }

    private void OnLocalStagesChanged()
    {
        Volatile.Write(ref _localStagesDirty, 1);
        Signal();
    }

    private void OnTransition()
    {
        Volatile.Write(ref _lastTransition, Environment.TickCount64);
        OnPlaceChanged();
    }

    private void OnDutyStart()
    {
        CancelLoad(_ => true);
        Signal();
    }

    private void OnZoneSwitchStart()
    {
        lock (_lock)
        {
            foreach (var tracked in _tracked.Values)
            {
                tracked.Load?.Scope.Cancel();
                tracked.Load = null;
                tracked.Placed = null;
                tracked.Interruptions = 0;
            }
        }
        OnTransition();
    }

    private void CancelLoad(Predicate<DecorLoad> match)
    {
        lock (_lock)
        {
            foreach (var load in _tracked.Values.Select(t => t.Load).OfType<DecorLoad>().Where(l => match(l))) load.Scope.Cancel();
        }
    }

    private void OnSwitched()
    {
        CancelLoad(load => _switches.IsOff(load.Shown.SwitchKeys, VisitSwitch.DecorNpc));
        Signal();
    }

    private void Signal()
    {
        if (Interlocked.Exchange(ref _signaled, 1) == 0) _wake.Release();
    }

    private void CheckInputs()
    {
        long awayTick = _dalamudUtil.LastAwayTick;
        bool changed = awayTick != _checkedAwayTick || _scenarioService.HasGroupsToRepair;
        if (awayTick != _checkedAwayTick) Interlocked.CompareExchange(ref _placeState, PlaceToCheck, PlaceKnown);
        _checkedAwayTick = awayTick;
        if (!changed && _stageShares.ShownNpcs is { Count: > 0 } shown)
        {
            lock (_lock) changed = shown.Any(HasChanged);
        }
        if (changed) Signal();
    }

    private bool HasChanged(ShownStageNpcs shown)
    {
        if (!_tracked.TryGetValue(shown.ShareId, out var tracked)) return true;
        var known = tracked.LastInputs;
        return ReadInputs(shown) with { Readable = known.Readable, Previewed = known.Previewed } != known || HasRoomAgain(tracked);
    }

    private bool NeedsRepair(TrackedDecor tracked)
        => tracked.Placed != null && _scenarioService.NeedsRepair(NpcGroupKey.ForDecor(tracked.Placed.Shown.ShareId));

    private bool HasRoomAgain(TrackedDecor tracked)
        => tracked.Placed is { State.Status: DecorNpcStatus.LimitReached } placed
            && _scenarioService.HasRoomFor(NpcGroupKey.ForDecor(placed.Shown.ShareId), placed.State.Expected);

    private async Task RunAsync(CancellationToken token)
    {
        int delay = Timeout.Infinite;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(delay, token).ConfigureAwait(false);
                Interlocked.Exchange(ref _signaled, 0);
                delay = await ReconcileAsync().ConfigureAwait(false) ? RecheckDelayMs : Timeout.Infinite;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Suivi des PNJ de décor en échec, nouvel essai");
                delay = ErrorDelayMs;
            }
        }
    }

    private async Task<bool> ReconcileAsync()
    {
        bool settled = IsSettled();
        bool waiting = await RefreshPlaceAsync(settled).ConfigureAwait(false);
        await RefreshLocalStagesAsync().ConfigureAwait(false);
        waiting |= ReconcilePreviews(settled, out var previewedSources);
        waiting |= ReconcileDecors(settled, previewedSources);
        return waiting;
    }

    private bool IsSettled()
    {
        if (_dalamudUtil.IsZoning) return false;
        long lastTransition = Math.Max(Volatile.Read(ref _lastTransition), _dalamudUtil.LastAwayTick);
        return DecorNpcPolicy.IsSettled(Environment.TickCount64, lastTransition);
    }

    private async Task<bool> RefreshPlaceAsync(bool settled)
    {
        int state = Volatile.Read(ref _placeState);
        if (state == PlaceKnown) return false;
        if (state == PlaceToCheck && !settled) return true;

        DecorPlace? place = null;
        if (settled)
        {
            Interlocked.Exchange(ref _placeState, PlaceKnown);
            place = await _scenarioService.GetDecorPlaceAsync().ConfigureAwait(false);
            if (place == null) Volatile.Write(ref _placeState, PlaceLost);
        }

        lock (_lock) _place = place;
        return place == null && (!settled || _dalamudUtil.IsLoggedIn);
    }

    private async Task RefreshLocalStagesAsync()
    {
        if (Interlocked.Exchange(ref _localStagesDirty, 0) == 0) return;

        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in await _stageShares.GetLocalStagesAsync().ConfigureAwait(false))
        {
            if (stage.IsVisible && _stageShares.ResolveLocalStagePath(stage) is { } path) visible.Add(path);
        }
        _visibleSources = visible;
    }

    private bool ReconcilePreviews(bool settled, out HashSet<string> previewedSources)
    {
        string? editedId;
        DecorPlace? place;
        lock (_lock)
        {
            editedId = _edited?.Scene.Id;
            place = _place;
        }

        previewedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var decor in _store.All())
        {
            bool editing = string.Equals(decor.Scene.Id, editedId, StringComparison.Ordinal);
            if (!DecorNpcPolicy.IsPreviewWanted(decor.Scene, place, _dalamudUtil.IsInDuty, editing, _visibleSources.Contains(decor.SourceFile))) continue;
            wanted.Add(decor.Scene.Id);
            previewedSources.Add(decor.SourceFile);
        }

        foreach (string sceneId in _scenarioService.PreviewedScenes.Where(id => !wanted.Contains(id)))
            Fire(() => _scenarioService.RemovePreviewAsync(sceneId), "Retrait de l'aperçu des PNJ");

        var live = _scenarioService.LivePreviews;
        var missing = wanted.Where(id => !live.Contains(id)).ToList();
        if (!settled) return missing.Count > 0;
        foreach (string sceneId in missing)
            Fire(() => _scenarioService.RefreshPreviewAsync(sceneId), "Aperçu des PNJ");
        return false;
    }

    private bool ReconcileDecors(bool settled, HashSet<string> previewedSources)
    {
        var shown = _stageShares.ShownNpcs;
        List<(ShownStageNpcs? Shown, TrackedDecor Tracked)> decors = [];
        lock (_lock)
        {
            foreach (var gone in _tracked.Where(t => shown.All(s => s.ShareId != t.Key)).ToList())
            {
                _tracked.Remove(gone.Key);
                decors.Add((null, gone.Value));
            }
            foreach (var decor in shown)
            {
                if (!_tracked.TryGetValue(decor.ShareId, out var tracked)) _tracked[decor.ShareId] = tracked = new TrackedDecor();
                decors.Add((decor, tracked));
            }
        }

        bool waiting = false;
        foreach (var (decor, tracked) in decors) waiting |= ReconcileDecor(decor, tracked, settled, previewedSources);
        PublishStates();
        return waiting;
    }

    private void PublishStates()
    {
        lock (_lock) _states = [.. _tracked.Values.Select(t => t.State)];
    }

    private bool ReconcileDecor(ShownStageNpcs? shown, TrackedDecor tracked, bool settled, HashSet<string> previewedSources)
    {
        var decoded = shown == null ? null : Decode(shown, tracked);
        var outdated = new HashSet<NpcGroupKey>();
        DecorLoad? started = null;
        bool waiting = false;

        lock (_lock)
        {
            var inputs = shown == null || decoded == null
                ? default
                : ReadInputs(shown) with { Readable = decoded.Readable, Previewed = IsPreviewed(shown, previewedSources) };
            tracked.LastInputs = inputs;
            var status = DecorNpcPolicy.Decide(inputs);
            bool held = status == DecorNpcStatus.OutOfReach;
            bool place = held || status == DecorNpcStatus.Loading;

            if (tracked.Load != null && (!place || held || tracked.Load.Scope.Token.IsCancellationRequested || !IsSameContent(tracked.Load.Shown, shown)))
            {
                tracked.Load.Scope.Cancel();
                outdated.Add(tracked.Load.Key);
                tracked.Load = null;
            }
            if (tracked.Placed != null && (!place || !IsSameContent(tracked.Placed.Shown, shown) || NeedsRepair(tracked) || (!held && (CanBeCompleted(tracked.Placed, shown) || HasRoomAgain(tracked)))))
            {
                outdated.Add(NpcGroupKey.ForDecor(tracked.Placed.Shown.ShareId));
                tracked.Placed = null;
                tracked.Interruptions = 0;
            }

            if (shown == null || decoded == null)
            {
                tracked.State = DecorNpcState.None;
            }
            else if (!place)
            {
                int placedCount = status == DecorNpcStatus.Shown ? decoded.Expected : 0;
                tracked.State = new DecorNpcState(shown.ShareId, status, decoded.Expected, placedCount, 0, decoded.ModBytes)
                {
                    Previewed = inputs.Previewed,
                };
            }
            else if (tracked.Placed != null)
            {
                tracked.State = tracked.Placed.State;
            }
            else if (held)
            {
                tracked.State = new DecorNpcState(shown.ShareId, status, decoded.Expected, 0, 0, decoded.ModBytes);
            }
            else
            {
                tracked.State = new DecorNpcState(shown.ShareId, DecorNpcStatus.Loading, decoded.Expected, 0, 0, decoded.ModBytes);
                waiting = tracked.Load == null && !settled;
                if (tracked.Load == null && settled) tracked.Load = started = new DecorLoad(shown, decoded);
            }
        }

        foreach (var key in outdated)
            Fire(() => _scenarioService.RemoveGroupAsync(key), "Retrait des PNJ du décor");
        if (started != null) Fire(() => LoadAsync(started), "Affichage des PNJ du décor");
        return waiting;
    }

    private DecodedDecor Decode(ShownStageNpcs shown, TrackedDecor tracked)
    {
        if (tracked.Decoded is { } known && IsSameContent(known.Shown, shown)) return known;
        var content = StageNpcCodec.Decode(shown.Block, shown.Translation, shown.Rotation, shown.Scale);
        content?.Entries.RemoveAll(e => e.IsOff);
        var decoded = new DecodedDecor(shown, content);
        if (!decoded.Readable) Logger.LogWarning("PNJ du décor {ShareId} illisibles, le décor reste affiché", shown.ShareId);
        tracked.Decoded = decoded;
        return decoded;
    }

    private async Task LoadAsync(DecorLoad load)
    {
        var token = load.Scope.Token;
        var entries = load.Decoded.Content!.Entries;
        var shareId = load.Shown.ShareId;
        try
        {
            using var progress = _loadTracker.Begin(HousingLoadPhase.CheckingFiles);
            var files = await _sceneFiles.ResolveOrDownloadAsync($"DecorNpc_{shareId:N}", entries, progress,
                StageNpcLimits.MaxDownloadBytes, token).ConfigureAwait(false);
            int missingFiles = NpcSceneFileResolver.CollectFiles(entries).Keys.Count(hash => !files.ContainsKey(hash));

            while (!IsSettled()) await Task.Delay(RecheckDelayMs, token).ConfigureAwait(false);

            int placed = await _scenarioService.ApplyGroupAsync(load.Key, entries, files, progress, token).ConfigureAwait(false);
            var status = DecorNpcPolicy.AfterPlacement(load.Decoded.Expected, placed, missingFiles, _scenarioService.HasRoomFor(load.Key, entries.Count));
            Logger.LogInformation("PNJ du décor {ShareId} : {Status}, {Placed} sur {Expected}, {Missing} fichier(s) absent(s)",
                shareId, status, placed, load.Decoded.Expected, missingFiles);
            Finish(load, status, placed, missingFiles);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Logger.LogDebug("PNJ du décor {ShareId} : affichage annulé", shareId);
        }
        catch (OperationCanceledException)
        {
            OnInterrupted(load);
        }
        catch (NpcModsTooLargeException ex)
        {
            Logger.LogWarning("PNJ du décor {ShareId} non affichés : {Total} octets de mods à télécharger, plafond dépassé", shareId, ex.TotalBytes);
            Finish(load, DecorNpcStatus.TooLarge, 0, 0);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "PNJ du décor {ShareId} non affichés, le décor reste en place", shareId);
            Finish(load, DecorNpcStatus.Failed, 0, 0);
        }
    }

    private void OnInterrupted(DecorLoad load)
    {
        bool retry;
        lock (_lock)
        {
            if (!_tracked.TryGetValue(load.Shown.ShareId, out var tracked) || !ReferenceEquals(tracked.Load, load)) return;
            retry = ++tracked.Interruptions < MaxInterruptions;
            if (retry) tracked.Load = null;
        }

        if (retry) Signal();
        else Finish(load, DecorNpcStatus.Failed, 0, 0);
    }

    private void Finish(DecorLoad load, DecorNpcStatus status, int placed, int missingFiles)
    {
        lock (_lock)
        {
            if (!_tracked.TryGetValue(load.Shown.ShareId, out var tracked) || !ReferenceEquals(tracked.Load, load) || load.Scope.Token.IsCancellationRequested) return;
            tracked.Load = null;
            tracked.Interruptions = 0;
            tracked.State = new DecorNpcState(load.Shown.ShareId, status, load.Decoded.Expected, placed, missingFiles, load.Decoded.ModBytes);
            tracked.Placed = new PlacedDecor(load.Shown, tracked.State);
        }
        PublishStates();
        Signal();
    }

    private DecorNpcInputs ReadInputs(ShownStageNpcs shown)
    {
        var config = _configService.Current;
        string author = shown.OwnerUid ?? string.Empty;
        var overrides = config.PairSyncOverrides.TryGetValue(author, out var entry) ? entry : null;
        return new DecorNpcInputs
        {
            HasNpcs = true,
            Hidden = _hidden.Contains(shown.ShareId) || _switches.IsOff(shown.SwitchKeys, VisitSwitch.DecorNpc),
            InDuty = _dalamudUtil.IsInDuty,
            OutOfReach = _place is { InteriorTerritoryId: 0 } here && OutdoorAreas.HasApproach(here.TerritoryId) && !_consent.IsReached(shown.ShareId),
            Disabled = DecorNpcPolicy.IsDisabled(config.DefaultDisableHousingScenarios, overrides?.DisableHousingScenarios,
                shown.Source == StageShareManager.AppliedStageSource.Catalog, config.DefaultDisableStages, overrides?.DisableStages),
        };
    }

    private bool IsOwn(ShownStageNpcs shown)
        => !string.IsNullOrEmpty(shown.OwnerUid) && string.Equals(shown.OwnerUid, _apiController.UID, StringComparison.Ordinal);

    private bool IsPreviewed(ShownStageNpcs shown, HashSet<string> previewedSources)
    {
        if (previewedSources.Count == 0 || !IsOwn(shown)) return false;
        var sources = shown.Source == StageShareManager.AppliedStageSource.Catalog
            ? _configService.Current.DecorCatalogSourceFiles
            : _configService.Current.StageShareSourceFiles;
        return sources.TryGetValue(shown.ShareId.ToString(), out string? path) && previewedSources.Contains(path);
    }

    private static bool IsSameContent(ShownStageNpcs known, ShownStageNpcs? current)
        => current != null
            && known.ShareId == current.ShareId
            && (ReferenceEquals(known.Block, current.Block) || known.Block.AsSpan().SequenceEqual(current.Block))
            && known.Translation == current.Translation
            && known.Rotation == current.Rotation
            && BitConverter.SingleToInt32Bits(known.Scale) == BitConverter.SingleToInt32Bits(current.Scale);

    private static bool CanBeCompleted(PlacedDecor placed, ShownStageNpcs? shown)
        => placed.State.Status != DecorNpcStatus.Shown && !ReferenceEquals(placed.Shown.Block, shown?.Block);

    private void Fire(Func<Task> operation, string what) => _ = RunSafeAsync(operation, what);

    private async Task RunSafeAsync(Func<Task> operation, string what)
    {
        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{What} : échec", what);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _lifetime.Stop();
            CancelLoad(_ => true);
        }
        base.Dispose(disposing);
    }
}
