using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;


public sealed class HousingNpcScenarioService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly HousingNpcScenarioStore _store;
    private readonly NativeNpcSpawner _spawner;
    private readonly LookAtService _lookAt;
    private readonly NpcLiveAppearanceService _liveAppearance;
    private readonly ArrScenarioFileService _arrScenarioFiles;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly NpcPoseCatalog _poseCatalog;
    private readonly HousingLoadTracker _loadTracker;
    private readonly NpcSceneFileResolver _sceneFiles;
    private readonly ApplicationSemaphoreService _applicationLimits;

    private const int MaxParallelSpawns = 3;
    private readonly HousingVisitScope _visit = new();
    private TaskCompletionSource _localPassStarted = CompletedPass();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly List<SpawnedNpc> _spawned = new();
    private LocationInfo? _currentLocation;
    private uint _currentInteriorTerritoryId;
    private readonly HashSet<string> _reassignHintShown = new(StringComparer.Ordinal);
    private int _nameSeq;

    private readonly Dictionary<nint, ActionRuntime> _runtimes = new();
    private readonly Dictionary<nint, Anchor> _anchors = new();
    // Variante de posture tenue au repos par acteur (0 = pose par défaut du jeu).
    private readonly Dictionary<nint, ushort> _poses = new();
    private readonly System.Diagnostics.Stopwatch _moveClock = System.Diagnostics.Stopwatch.StartNew();
    private float _poseHoldLeft;

    private sealed class Anchor
    {
        public System.Numerics.Vector3 Pos;
        public float Rot;
    }

    private const float WalkSpeed = 2.5f;   // y/s
    private const float RunSpeed = 6.3f;    // y/s
    private const float TurnSpeed = 6.3f;   // rad/s
    private const float ArriveEps = 0.05f;
    private const float PostEmotePause = 1f;        // délai par défaut après la fin d'une emote
    private const float DefaultTimelineDuration = 3f; // durée par défaut d'une action Timeline
    private const float SyncTimeoutSeconds = 30f;    // garde-fou de la barrière Sync
    private const float MaxEmoteWaitSeconds = 20f; // garde-fou des émotes sans durée.
    private const float PoseHoldInterval = 0.5f;   // fréquence de reprise des variantes de posture

    private sealed record SpawnedNpc(nint Address, NpcLiveHandle? Live, bool Shared, string EntryId);

    // État d'exécution de la séquence d'actions d'un PNJ (avancée chaque frame).
    private sealed class ActionRuntime
    {
        public NpcAction[] Actions = System.Array.Empty<NpcAction>();
        public string GroupId = string.Empty; // scène d'appartenance (barrière Sync entre PNJ d'une même scène)
        public bool AtSync;                   // en attente à un point de rendez-vous
        public float SyncTimeout;             // garde-fou si un PNJ ne se présente jamais
        public bool Looping = true;
        public float LoopDelay;
        public int Index;
        public bool Finished;

        public float WaitLeft;      // pause générique (Wait, post-emote, délai de boucle, démarrage)
        public int PathIndex;       // point courant d'une action Path
        public bool AwaitingEmote;  // attente de la fin de l'emote courante
        public float EmoteGrace;    // délai min avant de tester IsEmoting
        public ushort CurrentEmote; // emote en cours (pour rejeu si boucle)
        public bool EmoteLoopThis;  // rejouer l'emote courante en boucle
        public bool EmoteStay;      // pose tenue : jouée une fois, jamais relancée
        public ushort HeldEmote;    // pose actuellement tenue (0 = aucune), pour ne pas la rejouer
        public float EmoteDuration; // durée forcée (0 = jusqu'à la fin une fois)
        public float EmoteElapsed;
        public float PoseSuspended; // le temps d'une action Timeline, la variante de pose ne reprend pas la main
    }

    // Génère un nom d'acteur valide et unique à partir d'un compteur.
    private static string MakeNpcName(int seq)
    {
        var sb = new System.Text.StringBuilder("Umbra Npc");
        int n = seq + 1;
        while (n > 0) { n--; sb.Append((char)('a' + (n % 26))); n /= 26; }
        return sb.ToString();
    }

    public HousingNpcScenarioService(ILogger<HousingNpcScenarioService> logger, MareMediator mediator,
        HousingNpcScenarioStore store, NativeNpcSpawner spawner, LookAtService lookAt,
        NpcLiveAppearanceService liveAppearance, ArrScenarioFileService arrScenarioFiles,
        DalamudUtilService dalamudUtil, NpcPoseCatalog poseCatalog, HousingLoadTracker loadTracker,
        NpcSceneFileResolver sceneFiles, ApplicationSemaphoreService applicationLimits)
        : base(logger, mediator)
    {
        _store = store;
        _spawner = spawner;
        _lookAt = lookAt;
        _liveAppearance = liveAppearance;
        _arrScenarioFiles = arrScenarioFiles;
        _dalamudUtil = dalamudUtil;
        _poseCatalog = poseCatalog;
        _loadTracker = loadTracker;
        _sceneFiles = sceneFiles;
        _applicationLimits = applicationLimits;

        Mediator.Subscribe<HousingPlotEnteredMessage>(this, msg =>
        {
            _currentLocation = msg.LocationInfo;
            _visit.Renew();
            Interlocked.Exchange(ref _localPassStarted, NewPass()).TrySetResult();
        });
        Mediator.Subscribe<HousingPlotSettledMessage>(this, msg =>
        {
            if (_currentLocation != msg.LocationInfo || _dalamudUtil.IsZoning) return;
            _visit.EnsureActive();
            _ = OnEnteredAsync(msg.LocationInfo);
        });
        Mediator.Subscribe<HousingPlotLeftMessage>(this, m =>
        {
            _visit.Cancel();
            _localPassStarted.TrySetResult();
            _ = OnLeftAsync();
        });
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ =>
        {
            _visit.Cancel();
            ForgetSpawned();
        });
        Mediator.Subscribe<HousingNpcAddRequestMessage>(this, m => { _ = DebugAddFromSelfAsync(); });
        Mediator.Subscribe<HousingNpcWipeMessage>(this, m => { _ = WipeCurrentRoomAsync(); });
        Mediator.Subscribe<FrameworkUpdateMessage>(this, m => OnFrameworkUpdate());
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _visit.Stop();
        bool gateHeld = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            gateHeld = await _gate.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token).ConfigureAwait(false);
            await DespawnAllInternalAsync(notifySharedPurged: false).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Despawn des PNJ à l'arrêt incomplet");
        }
        finally
        {
            if (gateHeld) _gate.Release();
        }
    }
    public LocationInfo? CurrentLocation => _currentLocation;

    private static TaskCompletionSource NewPass() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource CompletedPass()
    {
        var pass = NewPass();
        pass.SetResult();
        return pass;
    }

    private async Task WaitForLocalPassAsync(CancellationToken token)
    {
        try
        {
            await _localPassStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Logger.LogDebug("Scènes locales toujours pas démarrées, la scène partagée n'attend plus");
        }
    }

    private async Task SpawnEntriesAsync(IReadOnlyCollection<(HousingNpcEntry Entry, string GroupId)> entries, bool shared,
        IReadOnlyDictionary<string, string> files, HousingLoadTracker.Operation load, CancellationToken token)
    {
        load.Enter(HousingLoadPhase.Placing, entries.Count);
        var options = new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = Math.Clamp(_applicationLimits.GetSnapshot().Limit, 1, MaxParallelSpawns),
        };
        await Parallel.ForEachAsync(entries, options, async (item, _) =>
        {
            using var progress = load.BeginItem();
            try
            {
                await SpawnEntryInternalAsync(item.Entry, item.GroupId, shared, files, token, progress).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                Logger.LogWarning(ex, "PNJ {EntryId} non créé, les autres continuent", item.Entry.Id);
            }
        }).ConfigureAwait(false);
        if (entries.Count > 0) load.Complete();
    }

    /// <summary>Plan intérieur du logement courant (0 si inconnu / hors housing).</summary>
    public uint CurrentInteriorTerritoryId => _currentInteriorTerritoryId;

    public string SelectedEntryId { get; set; } = string.Empty;
    public nint TryGetSpawnedAddress(string entryId)
    {
        lock (_stateLock)
            return _spawned.Find(s => string.Equals(s.EntryId, entryId, StringComparison.Ordinal))?.Address ?? nint.Zero;
    }
    
    public void SetEntryTransformLive(string sceneId, string entryId, System.Numerics.Vector3 position, float rotation)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null) return;
        entry.X = position.X;
        entry.Y = position.Y;
        entry.Z = position.Z;
        entry.Rotation = rotation;

        var addr = TryGetSpawnedAddress(entryId);
        if (addr != nint.Zero) Move(addr, position, rotation);
    }

    // Déplace un acteur ET mémorise sa position voulue, pour la ré-imposer chaque frame (anti-gravité).
    private void Move(nint addr, System.Numerics.Vector3 position, float rotation)
    {
        lock (_stateLock)
        {
            if (_anchors.TryGetValue(addr, out var a)) { a.Pos = position; a.Rot = rotation; }
        }
        NativeNpcSpawner.SetTransform(addr, position, rotation);
    }

    public List<HousingNpcScenario> ScenesForCurrentRoom()
        => _currentLocation is { } loc ? _store.ScenesForLocation(loc) : new();
    
    public (int Total, int Shared) SpawnedCounts
    {
        get
        {
            lock (_stateLock)
                return (_spawned.Count, _spawned.Count(s => s.Shared));
        }
    }
    public async Task DespawnVisibleAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DespawnAllInternalAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    
    public HousingNpcScenario? AdoptSharedSceneForEditing(HousingNpcScenario scene, Guid shareId, string description, int sourceRevision)
    {
        if (_currentLocation is not { } loc) return null;

        var title = string.IsNullOrWhiteSpace(description)
            ? Loc.Get("HousingNpc.Editor.DelegatedSceneTitle")
            : description;

        var adopted = _store.AdoptSharedScene(scene, shareId, loc, _currentInteriorTerritoryId, title, sourceRevision);
        Logger.LogInformation("Scène déléguée {ShareId} adoptée localement pour édition ({Count} PNJ)", shareId, adopted.Entries.Count);
        return adopted;
    }
    
    public async Task SetAllScenesEnabledAsync(bool enabled)
    {
        if (_currentLocation is not { } loc) return;

        var scenes = _store.ScenesForLocation(loc);
        bool changed = false;
        foreach (var scene in scenes.Where(s => s.Enabled != enabled))
        {
            scene.Enabled = enabled;
            changed = true;
        }

        if (!changed) return;

        _store.SaveChanges();
        await RefreshAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Scènes rattachées à un autre logement. Un déménagement ne détruit rien : les scènes restent
    /// dans le fichier, seule la clé de localisation ne correspond plus. Elles sont récupérables via
    /// <see cref="ReassignSceneToCurrentAsync"/>.
    /// </summary>
    /// <summary>Copies de travail issues d'une délégation, tous logements confondus.</summary>
    public List<HousingNpcScenario> DelegatedWorkingCopies()
        => _store.AllScenes()
            .Where(s => s.LinkedShareIsDelegated && !string.IsNullOrEmpty(s.LinkedShareId))
            .ToList();

    public List<HousingNpcScenario> OrphanScenes()
        => _currentLocation is { } loc ? _store.ScenesNotAtLocation(loc) : _store.AllScenes();

    /// <summary>
    /// true si la scène a été créée dans un intérieur de même plan que le logement courant : les
    /// coordonnées des PNJ y restent valides. false si le plan diffère, null si l'origine est inconnue.
    /// </summary>
    public bool? IsLayoutCompatible(HousingNpcScenario scene)
    {
        if (scene.InteriorTerritoryId == 0 || _currentInteriorTerritoryId == 0) return null;
        return scene.InteriorTerritoryId == _currentInteriorTerritoryId;
    }

    /// <summary>Ré-attribue une scène au logement courant (déménagement).</summary>
    public async Task<bool> ReassignSceneToCurrentAsync(string sceneId)
    {
        if (_currentLocation is not { } loc)
        {
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedHousing"), NotificationType.Error));
            return false;
        }

        if (!_store.ReassignScene(sceneId, loc, _currentInteriorTerritoryId)) return false;

        Logger.LogInformation("Scène {SceneId} ré-attribuée au logement courant {Server}:{Territory}:{Ward}:{House}:{Division}:{Room}",
            sceneId, loc.ServerId, loc.TerritoryId, loc.WardId, loc.HouseId, loc.DivisionId, loc.RoomId);

        await RefreshAsync().ConfigureAwait(false);
        Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.SceneReassigned"), NotificationType.Info));
        return true;
    }

    public Task RefreshAsync()
        => _currentLocation is { } loc ? OnEnteredAsync(loc) : Task.CompletedTask;

    public async Task<string?> CreateSceneAsync(string title)
    {
        if (_currentLocation is not { } loc) return null;
        var scene = _store.CreateScene(loc, title, _currentInteriorTerritoryId);
        await RefreshAsync().ConfigureAwait(false);
        return scene.Id;
    }

    public async Task RemoveSceneAsync(string sceneId)
    {
        _store.RemoveScene(sceneId);
        await RefreshAsync().ConfigureAwait(false);
    }

    public async Task RemoveEntryAsync(string sceneId, string entryId)
    {
        _store.RemoveEntry(sceneId, entryId);
        await RefreshAsync().ConfigureAwait(false);
    }

    public async Task MoveEntryToPlayerAsync(string sceneId, string entryId)
    {
        var entry = _store.GetScene(sceneId)?.Entries.FirstOrDefault(e => string.Equals(e.Id, entryId, StringComparison.Ordinal));
        if (entry == null) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        var (position, rotation) = transform.Value;
        entry.X = position.X;
        entry.Y = position.Y;
        entry.Z = position.Z;
        entry.Rotation = rotation;
        _store.SaveChanges();
        await RefreshAsync().ConfigureAwait(false);
    }

    public async Task PersistAndRefreshAsync()
    {
        _store.SaveChanges();
        await RefreshAsync().ConfigureAwait(false);
    }

    public void PersistScenes() => _store.SaveChanges();
    
    private static CharacterData WithoutMods(CharacterData data) => new()
    {
        GlamourerData = data.GlamourerData,
        CustomizePlusData = data.CustomizePlusData,
        HeelsData = data.HeelsData,
        HonorificData = data.HonorificData,
        MoodlesData = data.MoodlesData,
        PetNamesData = data.PetNamesData,
        ManipulationData = string.Empty,
        FileReplacements = new(),
    };

    private HousingNpcEntry? FindEntry(string sceneId, string entryId)
        => _store.GetScene(sceneId)?.Entries.FirstOrDefault(e => string.Equals(e.Id, entryId, StringComparison.Ordinal));
    
    public async Task AddMovementAtPlayerAsync(string sceneId, string entryId, bool run)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        var (position, _) = transform.Value;
        entry.Actions.Add(new NpcMovementAction
        {
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Speed = run ? NpcMoveSpeed.Run : NpcMoveSpeed.Walk,
        });
        _store.SaveChanges();
        await RefreshAsync().ConfigureAwait(false);
    }

    public async Task AddPathPointAtPlayerAsync(string sceneId, string entryId, int actionIndex, bool run)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null || actionIndex < 0 || actionIndex >= entry.Actions.Count) return;
        if (entry.Actions[actionIndex] is not NpcPathAction path) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        var (position, _) = transform.Value;
        path.Points.Add(new NpcPathPoint
        {
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Speed = run ? NpcMoveSpeed.Run : NpcMoveSpeed.Walk,
        });
        _store.SaveChanges();
        await RefreshAsync().ConfigureAwait(false);
    }

    public async Task SetActionRotationToPlayerAsync(string sceneId, string entryId, int actionIndex)
    {
        var entry = FindEntry(sceneId, entryId);
        if (entry == null || actionIndex < 0 || actionIndex >= entry.Actions.Count) return;
        if (entry.Actions[actionIndex] is not NpcRotationAction rot) return;
        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null) return;
        rot.TargetRotation = transform.Value.Rotation;
        _store.SaveChanges();
        await RefreshAsync().ConfigureAwait(false);
    }

    private async Task OnEnteredAsync(LocationInfo loc)
    {
        _currentLocation = loc;
        try
        {
            _currentInteriorTerritoryId = await _dalamudUtil.GetInteriorTerritoryIdAsync().ConfigureAwait(false);
            _store.StampInteriorTerritory(loc, _currentInteriorTerritoryId);
        }
        catch (Exception ex)
        {
            _currentInteriorTerritoryId = 0;
            Logger.LogWarning(ex, "Lecture du plan intérieur échouée");
        }

        bool nothingHere = false;
        var token = _visit.Token;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _localPassStarted.TrySetResult();
        try
        {
            await DespawnAllInternalAsync().ConfigureAwait(false);

            var scenes = _store.ScenesForLocation(loc).Where(s => s.Enabled).ToList();
            int total = scenes.Sum(s => s.Entries.Count);
            if (total == 0)
            {
                nothingHere = true;
                return;
            }

            Logger.LogInformation("Scènes PNJ : {SceneCount} scène(s) activée(s), {NpcCount} PNJ pour la room {Server}:{Territory}:{Ward}:{House}:{Division}:{Room}",
                scenes.Count, total, loc.ServerId, loc.TerritoryId, loc.WardId, loc.HouseId, loc.DivisionId, loc.RoomId);

            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var entries = scenes.SelectMany(s => s.Entries.Select(e => (Entry: e, GroupId: s.Id))).ToList();
            using var load = _loadTracker.Begin(HousingLoadPhase.CheckingFiles);
            var files = await _sceneFiles.ResolveAsync(NpcSceneFileResolver.CollectFiles(entries.Select(e => e.Entry)).Keys, load, token).ConfigureAwait(false);
            await SpawnEntriesAsync(entries, shared: false, files, load, token).ConfigureAwait(false);
            Logger.LogInformation("Scènes PNJ : {NpcCount} PNJ en place en {Elapsed} ms", total, elapsed.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Logger.LogDebug("Scènes PNJ interrompues : logement quitté");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Spawn du scénario PNJ échoué");
        }
        finally
        {
            _gate.Release();
        }

        // Hors du verrou : purement informatif, et l'aller-retour framework n'a pas à le retenir.
        if (nothingHere) await SuggestReassignAsync(loc).ConfigureAwait(false);
    }

    private async Task OnLeftAsync()
    {
        _currentLocation = null;
        _currentInteriorTerritoryId = 0;
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DespawnAllInternalAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Chez soi, sans aucune scène pour ce logement mais avec des scènes rattachées ailleurs : signale
    /// une fois (par logement et par session) qu'elles sont récupérables, sinon l'utilisateur les croit perdues.
    /// </summary>
    private async Task SuggestReassignAsync(LocationInfo loc)
    {
        try
        {
            string key = $"{loc.ServerId}:{loc.TerritoryId}:{loc.WardId}:{loc.HouseId}:{loc.DivisionId}:{loc.RoomId}";
            if (!_reassignHintShown.Add(key)) return;

            var orphans = _store.ScenesNotAtLocation(loc).Where(s => s.Entries.Count > 0).ToList();
            if (orphans.Count == 0) return;

            // Ne rien suggérer chez les autres : la réattribution n'a de sens que dans son propre logement.
            if (!await _dalamudUtil.RunOnFrameworkThread(() => _dalamudUtil.OwnsCurrentHouse()).ConfigureAwait(false)) return;

            // Un plan différent invaliderait les coordonnées : on ne pousse la suggestion que si
            // au moins une scène est géométriquement compatible, ou d'origine inconnue.
            if (_currentInteriorTerritoryId != 0
                && orphans.All(s => s.InteriorTerritoryId != 0 && s.InteriorTerritoryId != _currentInteriorTerritoryId))
                return;

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"),
                string.Format(Loc.Get("HousingNpc.Notif.OrphanScenes"), orphans.Count), NotificationType.Info,
                TimeSpan.FromSeconds(12)));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Suggestion de réattribution échouée");
        }
    }

    
    
    public async Task ApplySharedSceneAsync(HousingNpcScenario scene, IReadOnlyDictionary<string, string> files,
        HousingLoadTracker.Operation load, CancellationToken token)
    {
        await WaitForLocalPassAsync(token).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _visit.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await DespawnSharedInternalAsync().ConfigureAwait(false);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            foreach (var entry in scene.Entries) entry.MigrateLegacyToActions();

            await SpawnEntriesAsync(scene.Entries.Select(e => (e, scene.Id)).ToList(), shared: true, files, load, linked.Token).ConfigureAwait(false);
            Logger.LogInformation("Scène partagée appliquée : {Count} PNJ en {Elapsed} ms", scene.Entries.Count, elapsed.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            await DespawnSharedInternalAsync().ConfigureAwait(false);
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task RemoveSharedSceneAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DespawnSharedInternalAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task DespawnSharedInternalAsync()
    {
        List<SpawnedNpc> shared;
        lock (_stateLock)
        {
            shared = _spawned.Where(s => s.Shared).ToList();
            if (shared.Count == 0) return;
            _spawned.RemoveAll(s => s.Shared);
            foreach (var npc in shared)
            {
                _runtimes.Remove(npc.Address);
                _anchors.Remove(npc.Address);
                _poses.Remove(npc.Address);
            }
        }

        foreach (var npc in shared)
        {
            try
            {
                if (npc.Live != null) await _liveAppearance.RevertAsync(npc.Live).ConfigureAwait(false);
                await _dalamudUtil.RunOnFrameworkThread(() => _spawner.Despawn(npc.Address)).ConfigureAwait(false);
            }
            catch (Exception ex) { Logger.LogWarning(ex, "Despawn PNJ partagé échoué ({Addr:X})", npc.Address); }
        }

        await ReleaseGPoseSlotIfIdleAsync().ConfigureAwait(false);
    }

    private Task SpawnEntryInternalAsync(HousingNpcEntry entry, string groupId, bool shared = false)
        => SpawnEntryInternalAsync(entry, groupId, shared, files: null, _visit.Token);

    private async Task SpawnEntryInternalAsync(HousingNpcEntry entry, string groupId, bool shared,
        IReadOnlyDictionary<string, string>? files, CancellationToken token, HousingLoadTracker.Operation.Item? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var name = MakeNpcName(Interlocked.Increment(ref _nameSeq) - 1);
        var pos = new System.Numerics.Vector3(entry.X, entry.Y, entry.Z);
        bool hasLive = entry.LiveData != null;

        // Avec du live data, le draw est différé : la collection Penumbra doit être en place avant
        // que le jeu ne charge le moindre modèle, sinon les pièces chargées entre-temps restent en
        // vanilla (de façon aléatoire — c'était le bug de la coupe de cheveux qui manquait).
        var actor = await _dalamudUtil.RunOnFrameworkThread(
            () => _spawner.Spawn(name, pos, entry.Rotation, entry.Appearance, 0, deferDraw: hasLive)).ConfigureAwait(false);
        if (actor == null) return;

        NpcLiveHandle? live = null;
        if (hasLive)
        {
            try
            {
                var preparation = await _liveAppearance.PrepareCollectionAsync(actor.Address, entry.LiveData!, files, token).ConfigureAwait(false);
                live = preparation.Handle;
                progress?.Reach(0.25f);
                if (!preparation.SafeToDraw)
                {
                    Logger.LogWarning("Spawn du PNJ abandonné : collection non confirmée sur son index, l'acteur est retiré");
                    await _dalamudUtil.RunOnFrameworkThread(() => _spawner.DespawnIfOwned(actor.Address, name)).ConfigureAwait(false);
                    return;
                }

                token.ThrowIfCancellationRequested();

                // Le draw ne démarre qu'ici, collection assignée ET confirmée effective.
                await _dalamudUtil.RunOnFrameworkThread(
                    () => _spawner.BeginDraw(actor.Address, entry.Appearance)).ConfigureAwait(false);

                await WaitUntilRenderedAsync(actor.Address, token).ConfigureAwait(false);
                progress?.Reach(0.6f);

                if (live != null)
                    await _liveAppearance.FinalizeAsync(live, entry.LiveData!, token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                await _dalamudUtil.RunOnFrameworkThread(
                    () => NativeNpcSpawner.ApplyDisplayFlags(actor.Address, entry.Appearance)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                bool cancelled = ex is OperationCanceledException && token.IsCancellationRequested;
                if (cancelled)
                    Logger.LogDebug("Spawn du PNJ annulé, nettoyage de l'acteur et de sa collection");
                else
                    Logger.LogWarning(ex, "Spawn du PNJ interrompu, nettoyage de l'acteur et de sa collection");
                try
                {
                    if (live != null) await _liveAppearance.RevertAsync(live).ConfigureAwait(false);
                    await _dalamudUtil.RunOnFrameworkThread(() => _spawner.DespawnIfOwned(actor.Address, name)).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    Logger.LogWarning(cleanupEx, "Nettoyage après spawn interrompu incomplet");
                }
                if (cancelled) throw;
                // On abandonne ce PNJ sans propager : les autres entrées de la scène doivent aboutir.
                return;
            }
        }

        var poseTimeline = _poseCatalog.Resolve(entry.PoseKey);
        if (poseTimeline == 0 && !string.IsNullOrEmpty(entry.PoseKey))
            Logger.LogWarning("Variante de pose « {Key} » inconnue de ce client, le PNJ garde la pose par défaut", entry.PoseKey);

        lock (_stateLock)
        {
            _spawned.Add(new SpawnedNpc(actor.Address, live, shared, entry.Id));
            _anchors[actor.Address] = new Anchor { Pos = pos, Rot = entry.Rotation };
            if (poseTimeline != 0) _poses[actor.Address] = poseTimeline;
        }

        if (poseTimeline != 0)
        {
            await _dalamudUtil.RunOnFrameworkThread(
                () => NativeNpcSpawner.PlayTimeline(actor.Address, poseTimeline)).ConfigureAwait(false);
        }

        if (entry.FacePlayer)
        {
            await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var p = _dalamudUtil.GetPlayerPointer();
                if (p != nint.Zero) _lookAt.LookAt(actor.Address, p);
            }).ConfigureAwait(false);
        }

        if (entry.Actions.Count > 0)
        {
            var runtime = new ActionRuntime
            {
                Actions = entry.Actions.ToArray(),
                GroupId = groupId,
                Looping = entry.Looping,
                LoopDelay = entry.LoopDelay,
                WaitLeft = 1f,
            };
            lock (_stateLock) _runtimes[actor.Address] = runtime;
        }
    }
    
    private async Task WaitUntilRenderedAsync(nint address, CancellationToken token, int timeoutMs = 6000)
    {
        const int stepMs = 100;
        for (int elapsed = 0; elapsed < timeoutMs; elapsed += stepMs)
        {
            bool rendered = await _dalamudUtil.RunOnFrameworkThread(
                () => _spawner.IsAlive(address) && NativeNpcSpawner.HasDrawObject(address)).ConfigureAwait(false);
            if (rendered) return;
            await Task.Delay(stepMs, token).ConfigureAwait(false);
        }
        Logger.LogWarning("PNJ {Addr:X} non rendu après {Timeout}ms — apparence appliquée malgré tout", address, timeoutMs);
    }
    
    private async Task DespawnAllInternalAsync(bool notifySharedPurged = true)
    {
        _lookAt.Clear();
        List<SpawnedNpc> spawned;
        lock (_stateLock)
        {
            _runtimes.Clear();
            _anchors.Clear();
            _poses.Clear();
            spawned = _spawned.ToList();
            _spawned.Clear();
        }

        if (notifySharedPurged && spawned.Exists(s => s.Shared))
            Mediator.Publish(new HousingNpcSharedScenePurgedMessage());

        foreach (var npc in spawned)
        {
            try
            {
                if (npc.Live != null) await _liveAppearance.RevertAsync(npc.Live).ConfigureAwait(false);
                await _dalamudUtil.RunOnFrameworkThread(() => _spawner.Despawn(npc.Address)).ConfigureAwait(false);
            }
            catch (Exception ex) { Logger.LogWarning(ex, "Despawn PNJ échoué ({Addr:X})", npc.Address); }
        }

        await ReleaseGPoseSlotIfIdleAsync().ConfigureAwait(false);
    }
    private async Task ReleaseGPoseSlotIfIdleAsync()
    {
        lock (_stateLock)
        {
            if (_spawned.Count != 0) return;
        }

        try
        {
            await _dalamudUtil.RunOnFrameworkThread(_spawner.ReleaseGPoseSlot).ConfigureAwait(false);
        }
        catch (Exception ex) { Logger.LogWarning(ex, "Libération du slot d'objet neutralisé échouée"); }
    }

    private void ForgetSpawned()
    {
        _lookAt.Clear();
        _spawner.ForgetGPoseSlot();
        List<SpawnedNpc> spawned;
        lock (_stateLock)
        {
            _runtimes.Clear();
            _anchors.Clear();
            _poses.Clear();
            spawned = _spawned.ToList();
            _spawned.Clear();
        }

        foreach (var npc in spawned)
        {
            if (npc.Live == null) continue;
            npc.Live.DisposeHandler();
            RevertLiveSafe(npc.Live);
        }
    }

    // Le revert n'est pas attendu (appelé depuis le framework thread), mais ne doit pas
    // remonter une exception non observée.
    private void RevertLiveSafe(NpcLiveHandle live)
    {
        _ = Task.Run(async () =>
        {
            try { await _liveAppearance.RevertAsync(live).ConfigureAwait(false); }
            catch (Exception ex) { Logger.LogWarning(ex, "Revert de l'apparence live échoué"); }
        });
    }

    // Appelé sous _stateLock depuis OnFrameworkUpdate.
    private void PruneDeadActors()
    {
        for (int i = _spawned.Count - 1; i >= 0; i--)
        {
            var npc = _spawned[i];
            if (_spawner.IsAlive(npc.Address)) continue;

            _runtimes.Remove(npc.Address);
            _anchors.Remove(npc.Address);
            _poses.Remove(npc.Address);
            _spawned.RemoveAt(i);
            if (npc.Live != null)
            {
                npc.Live.DisposeHandler();
                RevertLiveSafe(npc.Live);
            }
            Logger.LogWarning("PNJ {Addr:X} disparu (acteur libéré par le jeu), état nettoyé", npc.Address);
        }
    }

    // ---- Moteur de séquence d'actions (avancé chaque frame) ----

    private void OnFrameworkUpdate()
    {
        float dt = (float)_moveClock.Elapsed.TotalSeconds;
        _moveClock.Restart();

        // Snapshots sous verrou : un spawn/despawn concurrent (thread pool) muterait les collections
        // en pleine itération. Le travail lui-même se fait hors verrou.
        KeyValuePair<nint, ActionRuntime>[] runtimes;
        lock (_stateLock)
        {
            if (_spawned.Count == 0) return;
            PruneDeadActors();
            if (_spawned.Count == 0) return;
            runtimes = _runtimes.ToArray();
        }

        if (runtimes.Length > 0 && dt > 0f && dt <= 0.5f)
        {
            foreach (var kv in runtimes)
            {
                try { AdvanceActions(kv.Key, kv.Value, dt); }
                catch (Exception ex) { Logger.LogWarning(ex, "Avance de séquence PNJ échouée"); }
            }
            ReleaseSyncBarriers(runtimes);
        }

        _poseHoldLeft -= dt;
        if (_poseHoldLeft <= 0f)
        {
            _poseHoldLeft = PoseHoldInterval;
            HoldPoses(runtimes);
        }

        // Snapshot pris APRÈS l'avance : les actions viennent de mettre les ancres à jour, les
        // ré-imposer depuis un état antérieur annulerait le déplacement de la frame.
        (nint Address, System.Numerics.Vector3 Pos, float Rot)[] anchors;
        lock (_stateLock)
        {
            anchors = _spawned
                .Where(n => _anchors.ContainsKey(n.Address))
                .Select(n => (n.Address, _anchors[n.Address].Pos, _anchors[n.Address].Rot))
                .ToArray();
        }

        foreach (var (address, pos, rot) in anchors)
            NativeNpcSpawner.SetTransform(address, pos, rot);
    }

    private static void ReleaseSyncBarriers(KeyValuePair<nint, ActionRuntime>[] runtimes)
    {
        foreach (var group in runtimes.Select(kv => kv.Value).GroupBy(r => r.GroupId, StringComparer.Ordinal))
        {
            var active = group.Where(r => !r.Finished).ToList();
            if (active.Count == 0 || !active.TrueForAll(r => r.AtSync)) continue;

            foreach (var rt in active)
            {
                rt.AtSync = false;
                Advance(rt);
            }
        }
    }
    
    /// <summary>
    /// Repose les variantes de posture que le jeu ou la séquence ont écrasées. Un PNJ sans séquence
    /// n'a personne d'autre pour le faire, et une séquence qui boucle repasse par des animations de
    /// déplacement : sans ce rattrapage, la pose ne tiendrait que jusqu'à la première action.
    /// </summary>
    private void HoldPoses(KeyValuePair<nint, ActionRuntime>[] runtimes)
    {
        nint[] addresses;
        lock (_stateLock)
        {
            if (_poses.Count == 0) return;
            addresses = _poses.Keys.ToArray();
        }

        foreach (var addr in addresses)
        {
            var runtime = Array.Find(runtimes, kv => kv.Key == addr).Value;
            if (runtime != null && ActionOwnsAnimation(runtime)) continue;
            if (!_spawner.IsAlive(addr)) continue;

            try { TryHoldPose(addr); }
            catch (Exception ex) { Logger.LogWarning(ex, "Reprise de la variante de pose échouée ({Addr:X})", addr); }
        }
    }

    private void RestIdle(nint addr)
    {
        if (TryHoldPose(addr)) return;
        if (NativeNpcSpawner.IsHoldingPose(addr)) return;
        NativeNpcSpawner.SetMovementAnim(addr, NativeNpcSpawner.MoveAnim.Idle);
    }

    /// <summary>Repose la variante de posture si l'acteur en a une et qu'il l'a perdue.</summary>
    private bool TryHoldPose(nint addr)
    {
        ushort timeline;
        lock (_stateLock)
        {
            if (!_poses.TryGetValue(addr, out timeline) || timeline == 0) return false;
        }

        if (NativeNpcSpawner.GetBaseOverride(addr) != timeline)
            NativeNpcSpawner.PlayTimeline(addr, timeline);
        return true;
    }

    private bool HasPoseVariant(nint addr)
    {
        lock (_stateLock) return _poses.TryGetValue(addr, out var t) && t != 0;
    }

    // La variante est reprise dès que le PNJ n'a rien de plus précis à jouer : une action de
    // déplacement, une émote en cours ou une action Timeline explicite gardent la main.
    private static bool ActionOwnsAnimation(ActionRuntime rt)
    {
        if (rt.PoseSuspended > 0f || rt.AwaitingEmote) return true;
        if (rt.Finished || rt.Index >= rt.Actions.Length) return false;
        return rt.Actions[rt.Index] is NpcMovementAction or NpcPathAction or NpcRotationAction or NpcTimelineAction;
    }

    private void AdvanceActions(nint addr, ActionRuntime rt, float dt)
    {
        if (rt.PoseSuspended > 0f) rt.PoseSuspended -= dt;
        if (rt.Actions.Length == 0 || rt.Finished) return;
        if (rt.Index >= rt.Actions.Length)
        {
            if (!rt.Looping) { rt.Finished = true; RestIdle(addr); return; }
            rt.Index = 0;
            rt.WaitLeft = rt.LoopDelay;
            return;
        }

        if (rt.WaitLeft > 0f) { rt.WaitLeft -= dt; return; }

        // Rendez-vous atteint : on attend les autres PNJ de la scène (libération dans ReleaseSyncBarriers).
        if (rt.AtSync)
        {
            rt.SyncTimeout -= dt;
            if (rt.SyncTimeout <= 0f) { rt.AtSync = false; Advance(rt); } // garde-fou : un PNJ ne se présente jamais
            return;
        }

        if (rt.AwaitingEmote)
        {
            rt.EmoteGrace -= dt;
            rt.EmoteElapsed += dt;
            if (rt.EmoteGrace > 0f) return;
            if (rt.EmoteStay)
            {
                // Pose tenue : l'émote a été jouée, on n'y retouche plus et on n'attend pas qu'elle
                // « finisse » — une pose assise ou couchée ne se termine jamais d'elle-même. La
                // relancer relèverait le PNJ pour le rasseoir aussitôt : c'est le va-et-vient
                // observé sur les PNJ assis. Une durée explicite reste respectée.
                if (rt.EmoteDuration > 0f && rt.EmoteElapsed < rt.EmoteDuration) return;
            }
            else if (rt.EmoteDuration > 0f)
            {
                if (rt.EmoteLoopThis && !NativeNpcSpawner.IsEmoting(addr)) NativeNpcSpawner.PlayEmote(addr, rt.CurrentEmote);
                if (rt.EmoteElapsed < rt.EmoteDuration) return;
            }
            else if (rt.EmoteElapsed < MaxEmoteWaitSeconds)
            {
                // Sans durée choisie, on attend la fin de l'émote — mais jamais au-delà du garde-fou.
                if (rt.EmoteLoopThis)
                {
                    if (!NativeNpcSpawner.IsEmoting(addr))
                        NativeNpcSpawner.PlayEmote(addr, rt.CurrentEmote);
                    return;
                }

                if (NativeNpcSpawner.IsEmoting(addr)) return;
            }
            else if (!rt.EmoteLoopThis)
            {
                // Une émote explicitement bouclée qui dure est le comportement demandé, pas une
                // anomalie : seule une émote unique qui ne se termine jamais mérite d'être signalée.
                Logger.LogDebug("Émote {Emote} sans durée toujours en cours après {Timeout}s, la séquence continue",
                    rt.CurrentEmote, MaxEmoteWaitSeconds);
            }

            rt.AwaitingEmote = false;
            rt.WaitLeft = PostEmotePause; 
            Advance(rt);
            return;
        }

        var action = rt.Actions[rt.Index];
        if (!action.Enabled) { Advance(rt); return; }

        switch (action)
        {
            case NpcEmoteAction e: StepEmote(addr, rt, e); break;
            case NpcMovementAction m: rt.HeldEmote = 0; StepMove(addr, rt, m.X, m.Y, m.Z, SpeedOf(m.Speed, m.CustomSpeed), AnimOf(m.Speed), dt); break;
            case NpcPathAction p: rt.HeldEmote = 0; StepPath(addr, rt, p, dt); break;
            case NpcRotationAction r: StepRotation(addr, rt, r.TargetRotation, dt); break;
            case NpcWaitAction w: rt.WaitLeft = w.Duration; RestIdle(addr); Advance(rt); break;
            // « Immobile » est une demande explicite de retour au repos : elle rompt la pose tenue par
            // une émote, mais laisse revenir la variante de posture, qui est justement ce repos-là.
            case NpcIdleAction: rt.HeldEmote = 0; RestIdle(addr); Advance(rt); break;
            case NpcVisibilityAction v: NativeNpcSpawner.SetVisible(addr, v.Visible); Advance(rt); break;
            case NpcTimelineAction t: rt.HeldEmote = 0; StepTimeline(addr, rt, t); break;
            case NpcSyncAction:
                RestIdle(addr);
                rt.AtSync = true;
                rt.SyncTimeout = SyncTimeoutSeconds;
                break;
            default: Advance(rt); break;
        }
    }

    private static void StepTimeline(nint addr, ActionRuntime rt, NpcTimelineAction t)
    {
        if (t.TimelineIds.Count == 0) { Advance(rt); return; }
        foreach (var id in t.TimelineIds) NativeNpcSpawner.PlayTimeline(addr, id);
        rt.WaitLeft = t.Duration > 0f ? t.Duration : DefaultTimelineDuration;
        rt.PoseSuspended = rt.WaitLeft;
        Advance(rt);
    }

    private void StepEmote(nint addr, ActionRuntime rt, NpcEmoteAction e)
    {
        if (e.Emote == 0) { Advance(rt); return; }

        // Une variante de posture est plus précise que la pose de base : jouer l'émote la ferait
        // sauter à chaque tour de séquence, pour la voir revenir aussitôt.
        if (e.StayInPose && HasPoseVariant(addr))
        {
            RestIdle(addr);
            rt.WaitLeft = MathF.Max(PostEmotePause, rt.LoopDelay);
            Advance(rt);
            return;
        }

        // Le PNJ tient déjà cette pose : la rejouer le relèverait pour le remettre dedans. C'est ce
        // qui faisait « resetter » un personnage assis à chaque tour de séquence, puisqu'une scène
        // boucle par défaut et qu'une pose tenue rend la main aussitôt.
        // On ne la rejoue que si le PNJ en est réellement sorti. C'est le jeu qui tranche : une émote
        // assise le ramène à sa pose, une émote debout l'en fait sortir — inutile de tenir une liste
        // des émotes compatibles avec la position assise, il suffit de regarder où il en est.
        if (e.StayInPose && rt.HeldEmote == e.Emote && NativeNpcSpawner.IsHoldingPose(addr))
        {
            rt.WaitLeft = MathF.Max(PostEmotePause, rt.LoopDelay);
            Advance(rt);
            return;
        }

        if (e.Loop && !e.StayInPose && rt.CurrentEmote == e.Emote && NativeNpcSpawner.IsEmoting(addr))
        {
            rt.AwaitingEmote = true;
            rt.EmoteGrace = 0.5f;
            rt.EmoteElapsed = 0f;
            rt.EmoteStay = false;
            rt.EmoteLoopThis = true;
            rt.EmoteDuration = e.Duration;
            return;
        }

        RestIdle(addr);
        NativeNpcSpawner.PlayEmote(addr, e.Emote);
        // La pose retenue survit à une émote intercalée : un PNJ assis qui salue reste assis, et
        // c'est IsHoldingPose qui dira au prochain tour s'il faut la rétablir ou non. L'effacer ici
        // faisait rejouer la pose à chaque tour — le PNJ se relevait pour se rasseoir aussitôt.
        if (e.StayInPose) rt.HeldEmote = e.Emote;
        rt.AwaitingEmote = true;
        rt.EmoteGrace = 0.5f;
        rt.EmoteElapsed = 0f;
        rt.CurrentEmote = e.Emote;
        // « Garder la pose » l'emporte sur « boucler » : les deux sont contradictoires, et c'est
        // le plus précis des deux qui dit ce que l'auteur de la scène veut vraiment.
        rt.EmoteStay = e.StayInPose;
        rt.EmoteLoopThis = e.Loop && !e.StayInPose;
        rt.EmoteDuration = e.Duration;
    }
    
    private void StepMove(nint addr, ActionRuntime rt, float x, float y, float z, float speed, NativeNpcSpawner.MoveAnim anim, float dt)
    {
        if (MoveToward(addr, new System.Numerics.Vector3(x, y, z), speed, anim, dt))
        {
            NativeNpcSpawner.SetMovementAnim(addr, NativeNpcSpawner.MoveAnim.Idle);
            Advance(rt);
        }
    }

    private void StepPath(nint addr, ActionRuntime rt, NpcPathAction p, float dt)
    {
        if (p.Points.Count == 0) { Advance(rt); return; }
        if (rt.PathIndex >= p.Points.Count) { NativeNpcSpawner.SetMovementAnim(addr, NativeNpcSpawner.MoveAnim.Idle); Advance(rt); return; }

        var pt = p.Points[rt.PathIndex];
        if (MoveToward(addr, new System.Numerics.Vector3(pt.X, pt.Y, pt.Z), SpeedOf(pt.Speed, pt.CustomSpeed), AnimOf(pt.Speed), dt))
            rt.PathIndex++;
    }

    private void StepRotation(nint addr, ActionRuntime rt, float targetRot, float dt)
    {
        float curRot = NativeNpcSpawner.GetRotation(addr);
        if (!AngleClose(curRot, targetRot, 0.06f))
        {
            Move(addr, NativeNpcSpawner.GetPosition(addr), RotateToward(curRot, targetRot, TurnSpeed * dt));
            return;
        }
        Move(addr, NativeNpcSpawner.GetPosition(addr), targetRot);
        Advance(rt);
    }

    // Avance d'un pas vers la cible. Tourne d'abord vers elle, puis translate. True quand arrivé.
    private bool MoveToward(nint addr, System.Numerics.Vector3 target, float speed, NativeNpcSpawner.MoveAnim anim, float dt)
    {
        var cur = NativeNpcSpawner.GetPosition(addr);
        float targetRot = MathF.Atan2(target.X - cur.X, target.Z - cur.Z);
        float curRot = NativeNpcSpawner.GetRotation(addr);

        if (!AngleClose(curRot, targetRot, 0.06f))
        {
            NativeNpcSpawner.SetMovementAnim(addr, anim);
            Move(addr, cur, RotateToward(curRot, targetRot, TurnSpeed * dt));
            return false;
        }

        float dist = System.Numerics.Vector3.Distance(cur, target);
        if (dist >= ArriveEps)
        {
            NativeNpcSpawner.SetMovementAnim(addr, anim);
            float t = MathF.Min(speed * dt / dist, 1f);
            var newPos = System.Numerics.Vector3.Lerp(cur, target, t);
            Move(addr, newPos, targetRot);
            if (System.Numerics.Vector3.Distance(newPos, target) >= ArriveEps) return false;
        }
        Move(addr, target, targetRot);
        return true;
    }

    private static float SpeedOf(NpcMoveSpeed s, float custom) => s switch
    {
        NpcMoveSpeed.Run => RunSpeed,
        NpcMoveSpeed.Custom => custom > 0f ? custom : WalkSpeed,
        _ => WalkSpeed,
    };

    private static NativeNpcSpawner.MoveAnim AnimOf(NpcMoveSpeed s)
        => s == NpcMoveSpeed.Run ? NativeNpcSpawner.MoveAnim.Running : NativeNpcSpawner.MoveAnim.Walking;

    private static void Advance(ActionRuntime rt)
    {
        rt.Index++;
        rt.PathIndex = 0;
        rt.AwaitingEmote = false;
        rt.EmoteElapsed = 0f;
    }

    private static float WrapAngle(float a)
    {
        while (a > MathF.PI) a -= MathF.Tau;
        while (a < -MathF.PI) a += MathF.Tau;
        return a;
    }

    private static bool AngleClose(float a, float b, float eps) => MathF.Abs(WrapAngle(a - b)) < eps;

    private static float RotateToward(float from, float to, float step)
    {
        float diff = WrapAngle(to - from);
        return MathF.Abs(diff) <= step ? to : from + (MathF.Sign(diff) * step);
    }

    public Task AddFromSelfAsync(string sceneId, string displayName) => AddCapturedAsync(sceneId, displayName, includeLive: false);
    public Task AddFromSelfLiveAsync(string sceneId, string displayName) => AddCapturedAsync(sceneId, displayName, includeLive: true);
    public IReadOnlyList<(string Path, string Title)> ListArrScenarios()
        => _arrScenarioFiles.ListLocalScenarios()
            .Select(f => (f.FilePath, string.IsNullOrWhiteSpace(f.Title) ? Path.GetFileNameWithoutExtension(f.FilePath) : f.Title))
            .ToList();

    public async Task ImportArrScenarioAsync(string path)
    {
        try
        {
            if (_currentLocation is not { } loc)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedHousing"), NotificationType.Error));
                return;
            }

            var parsed = ArrScenarioImporter.Parse(path);
            var title = string.IsNullOrWhiteSpace(parsed.Title) ? Path.GetFileNameWithoutExtension(path) : parsed.Title;
            var scene = _store.CreateScene(loc, title, _currentInteriorTerritoryId);

            foreach (var npc in parsed.Npcs)
            {
                scene.Entries.Add(new HousingNpcEntry
                {
                    DisplayName = npc.Name,
                    Appearance = npc.Appearance,
                    X = npc.X,
                    Y = npc.Y,
                    Z = npc.Z,
                    Rotation = npc.Rotation,
                    FacePlayer = npc.FacePlayer,
                    Actions = npc.Actions,
                    Looping = parsed.Looping,
                    LoopDelay = parsed.LoopDelay,
                });
            }
            _store.SaveChanges();
            await RefreshAsync().ConfigureAwait(false);

            Logger.LogInformation("Import ARR : {Npcs} PNJ, {Skipped} action(s) ignorée(s)", parsed.Npcs.Count, parsed.SkippedActions);
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"),
                string.Format(Loc.Get("HousingNpc.Notif.ArrImported"), parsed.Npcs.Count), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Import du scénario ARR échoué");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.ImportFailed"), NotificationType.Error));
        }
    }

    // Importe un .chara (Anamnesis/Brio/Ktisis) et spawne le PNJ à la position du joueur.
    public async Task AddFromCharaFileAsync(string sceneId, string path)
    {
        try
        {
            if (string.IsNullOrEmpty(sceneId) || _store.GetScene(sceneId) == null)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedScene"), NotificationType.Error));
                return;
            }

            var loc = await _dalamudUtil.GetMapDataAsync().ConfigureAwait(false);
            if (loc.HouseId == 0)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedHousing"), NotificationType.Error));
                return;
            }

            var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
            if (transform == null) return;
            var (position, rotation) = transform.Value;

            var (appearance, nickname) = AnamnesisCharaImporter.Parse(path);

            var entry = new HousingNpcEntry
            {
                DisplayName = string.IsNullOrWhiteSpace(nickname) ? Path.GetFileNameWithoutExtension(path) : nickname,
                Appearance = appearance,
                X = position.X,
                Y = position.Y,
                Z = position.Z,
                Rotation = rotation,
            };
            _store.AddEntryToScene(sceneId, entry);

            await _gate.WaitAsync().ConfigureAwait(false);
            try { await SpawnEntryInternalAsync(entry, sceneId).ConfigureAwait(false); }
            finally { _gate.Release(); }

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.Added"), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Import .chara échoué");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.ImportFailed"), NotificationType.Error));
        }
    }

    // Commande debug /usync npcadd : crée/réutilise une scène par défaut et y capture le joueur.
    private async Task<(NpcAppearance Appearance, CharacterData? LiveData)?> CaptureAppearanceAsync(
        nint sourceAddr, bool includeLive, (Guid Id, string Name)? glamourerDesign)
    {
        var appearance = await _dalamudUtil.RunOnFrameworkThread(() => NativeNpcSpawner.ReadAppearance(sourceAddr)).ConfigureAwait(false);

        if (glamourerDesign.HasValue)
        {
            var (designData, designAppearance) = await _liveAppearance.CaptureDesignOnSelfAsync(glamourerDesign.Value.Id).ConfigureAwait(false);
            if (designData == null)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.DesignFailed"), NotificationType.Error));
                return null;
            }
            if (designAppearance != null) appearance = designAppearance;
            return (appearance, designData);
        }

        var live = await _liveAppearance.CaptureSelfAsync().ConfigureAwait(false);
        if (live == null)
        {
            Logger.LogWarning("Capture du live data échouée, apparence brute seule conservée");
            return (appearance, null);
        }

        Logger.LogInformation("Capture PNJ : {Mode}", includeLive ? "AVEC les mods" : "SANS les mods");
        return (appearance, includeLive ? live : WithoutMods(live));
    }
    
    public async Task ReplaceEntryAppearanceFromCharaFileAsync(string sceneId, string entryId, string path)
    {
        try
        {
            var entry = FindEntry(sceneId, entryId);
            if (entry == null) return;

            var (appearance, _) = AnamnesisCharaImporter.Parse(path);
            entry.Appearance = appearance;
            entry.LiveData = null;
            _store.SaveChanges();

            await _gate.WaitAsync().ConfigureAwait(false);
            try { await RespawnEntryInternalAsync(entry, sceneId).ConfigureAwait(false); }
            finally { _gate.Release(); }

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.AppearanceReplaced"), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Remplacement de l'apparence depuis un .chara échoué");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.ImportFailed"), NotificationType.Error));
        }
    }

    public Task ReplaceEntryAppearanceFromSelfAsync(string sceneId, string entryId, bool includeLive)
        => ReplaceEntryAppearanceAsync(sceneId, entryId, includeLive, null);

    public Task ReplaceEntryAppearanceFromDesignAsync(string sceneId, string entryId, Guid designId, string designName)
        => ReplaceEntryAppearanceAsync(sceneId, entryId, true, (designId, designName));
    
    private async Task ReplaceEntryAppearanceAsync(string sceneId, string entryId, bool includeLive,
        (Guid Id, string Name)? glamourerDesign)
    {
        try
        {
            var entry = FindEntry(sceneId, entryId);
            if (entry == null) return;

            var sourceAddr = await _dalamudUtil.RunOnFrameworkThread(_dalamudUtil.GetPlayerPointer).ConfigureAwait(false);
            if (sourceAddr == nint.Zero)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NoPlayer"), NotificationType.Error));
                return;
            }

            var captured = await CaptureAppearanceAsync(sourceAddr, includeLive, glamourerDesign).ConfigureAwait(false);
            if (captured == null) return;

            entry.Appearance = captured.Value.Appearance;
            entry.LiveData = captured.Value.LiveData;
            _store.SaveChanges();

            await _gate.WaitAsync().ConfigureAwait(false);
            try { await RespawnEntryInternalAsync(entry, sceneId).ConfigureAwait(false); }
            finally { _gate.Release(); }

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.AppearanceReplaced"), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Remplacement de l'apparence du PNJ échoué");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.AddFailed"), NotificationType.Error));
        }
    }

    private async Task RespawnEntryInternalAsync(HousingNpcEntry entry, string sceneId)
    {
        SpawnedNpc? existing;
        lock (_stateLock)
        {
            existing = _spawned.Find(s => string.Equals(s.EntryId, entry.Id, StringComparison.Ordinal));
            if (existing != null)
            {
                _spawned.Remove(existing);
                _runtimes.Remove(existing.Address);
                _anchors.Remove(existing.Address);
                _poses.Remove(existing.Address);
            }
        }

        if (existing != null)
        {
            try
            {
                if (existing.Live != null) await _liveAppearance.RevertAsync(existing.Live).ConfigureAwait(false);
                await _dalamudUtil.RunOnFrameworkThread(() => _spawner.Despawn(existing.Address)).ConfigureAwait(false);
            }
            catch (Exception ex) { Logger.LogWarning(ex, "Despawn du PNJ à rhabiller échoué ({Addr:X})", existing.Address); }
        }

        await SpawnEntryInternalAsync(entry, sceneId, shared: existing?.Shared ?? false).ConfigureAwait(false);
    }

    private async Task DebugAddFromSelfAsync()
    {
        var loc = await _dalamudUtil.GetMapDataAsync().ConfigureAwait(false);
        if (loc.HouseId == 0)
        {
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedHousing"), NotificationType.Error));
            return;
        }
        var sceneId = _store.ScenesForLocation(loc).FirstOrDefault()?.Id
            ?? _store.CreateScene(loc, "Scène", _currentInteriorTerritoryId).Id;
        await AddFromSelfAsync(sceneId, string.Empty).ConfigureAwait(false);
    }

    // Liste des designs Glamourer (pour l'UI « Capturer depuis Glamourer »).
    public Task<List<(Guid Id, string Name)>> GetGlamourerDesignsAsync() => _liveAppearance.GetDesignsAsync();

    // Capture un PNJ dont l'apparence provient d'un design Glamourer (mods du perso conservés).
    public Task AddFromGlamourerDesignAsync(string sceneId, Guid designId, string designName)
        => AddCapturedAsync(sceneId, string.Empty, includeLive: true, (designId, designName));

    private async Task AddCapturedAsync(string sceneId, string displayName, bool includeLive, (Guid Id, string Name)? glamourerDesign = null)
    {
        try
        {
            if (string.IsNullOrEmpty(sceneId) || _store.GetScene(sceneId) == null)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedScene"), NotificationType.Error));
                return;
            }

            var loc = await _dalamudUtil.GetMapDataAsync().ConfigureAwait(false);
            if (loc.HouseId == 0)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NeedHousing"), NotificationType.Error));
                return;
            }

            var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
            if (transform == null) return;
            var (position, rotation) = transform.Value;
            var playerName = await _dalamudUtil.GetPlayerNameAsync().ConfigureAwait(false);

            var sourceAddr = await _dalamudUtil.RunOnFrameworkThread(_dalamudUtil.GetPlayerPointer).ConfigureAwait(false);
            if (sourceAddr == nint.Zero)
            {
                Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NoPlayer"), NotificationType.Error));
                return;
            }

            var captured = await CaptureAppearanceAsync(sourceAddr, includeLive, glamourerDesign).ConfigureAwait(false);
            if (captured == null) return; // notification déjà publiée

            var (appearance, liveData) = captured.Value;
            var defaultName = glamourerDesign?.Name ?? playerName;
            var entry = new HousingNpcEntry
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? defaultName : displayName,
                Appearance = appearance,
                LiveData = liveData,
                X = position.X,
                Y = position.Y,
                Z = position.Z,
                Rotation = rotation,
            };
            _store.AddEntryToScene(sceneId, entry);

            await _gate.WaitAsync().ConfigureAwait(false);
            try { await SpawnEntryInternalAsync(entry, sceneId).ConfigureAwait(false); }
            finally { _gate.Release(); }

            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.Added"), NotificationType.Info));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Capture PNJ housing échouée");
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.AddFailed"), NotificationType.Error));
        }
    }

    private async Task WipeCurrentRoomAsync()
    {
        var loc = _currentLocation;
        if (loc == null)
        {
            Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), Loc.Get("HousingNpc.Notif.NothingToClear"), NotificationType.Info));
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DespawnAllInternalAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }

        int removed = _store.ClearForLocation(loc.Value);
        Mediator.Publish(new NotificationMessage(Loc.Get("HousingNpc.Notif.Title"), string.Format(Loc.Get("HousingNpc.Notif.RoomCleared"), removed), NotificationType.Info));
    }

    protected override void Dispose(bool disposing)
    {
        // Le despawn a lieu dans StopAsync ; ici on ne fait que relâcher l'état résiduel si le
        // service a été disposé sans passer par l'arrêt du host.
        if (disposing)
        {
            lock (_stateLock)
            {
                _spawned.Clear();
                _runtimes.Clear();
                _anchors.Clear();
                _poses.Clear();
            }
            // _gate n'est volontairement pas disposé : le service est disposé deux fois (Dalamud +
            // arrêt du IHost) et une opération encore en vol ferait un WaitAsync sur un sémaphore mort.
        }
        base.Dispose(disposing);
    }
}
