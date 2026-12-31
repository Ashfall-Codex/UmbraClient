using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.API.Dto.HousingShare;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.WebAPI.SignalR;

namespace UmbraSync.Modules.Housing.Services;

public sealed class PlaceManager : DisposableMediatorSubscriberBase
{
    public const int MaxNameLength = PlaceImportPolicy.MaxNameLength;
    private const int PairChangeDelayMs = 10_000;
    private const int NoSyncPlanned = -1;
    private const int MaxFetchRetries = 5;

    private readonly ApiController _apiController;
    private readonly HousingShareManager _furniture;
    private readonly HousingScenarioManager _scenarios;
    private readonly StageShareManager _stages;
    private readonly HousingNpcScenarioService _npcService;
    private readonly HousingNpcScenarioStore _sceneStore;
    private readonly PairManager _pairManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private IReadOnlyList<PlaceEntryDto> _places = [];
    private int _pending;
    private int _session;
    private int _operationSession;
    private int _audienceSyncSession = NoSyncPlanned;
    private volatile bool _pairsReady;
    private volatile bool _fetched;
    private int _fetchRetries;
    private readonly HousingVisitScope _lifetime = new();
    private readonly Dictionary<Guid, PlaceTitleText> _lastTitles = [];

    public PlaceManager(ILogger<PlaceManager> logger, MareMediator mediator, ApiController apiController,
        HousingShareManager furniture, HousingScenarioManager scenarios, StageShareManager stages,
        HousingNpcScenarioService npcService, HousingNpcScenarioStore sceneStore, PairManager pairManager,
        DalamudUtilService dalamudUtil) : base(logger, mediator)
    {
        _apiController = apiController;
        _furniture = furniture;
        _scenarios = scenarios;
        _stages = stages;
        _npcService = npcService;
        _sceneStore = sceneStore;
        _pairManager = pairManager;
        _dalamudUtil = dalamudUtil;

        Mediator.Subscribe<ConnectedMessage>(this, _ => OnConnected());
        Mediator.Subscribe<PairListChangedMessage>(this, _ => OnPairListChanged());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => Reset());
        if (apiController.IsConnected) OnConnected();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _lifetime.Stop();
        base.Dispose(disposing);
    }

    public IReadOnlyList<PlaceEntryDto> Places
    {
        get { lock (_stateLock) return _places; }
    }

    public bool IsLoaded { get; private set; }
    public bool IsFetched => _fetched;
    public bool IsSupported { get; private set; } = true;
    public bool IsBusy => Volatile.Read(ref _pending) > 0;
    public string? LastError { get; private set; }
    public HubSuccess? LastSuccess { get; private set; }
    public bool IsPublishing => _furniture.IsBusy || _scenarios.IsBusy || _stages.IsBusy;

    public void ClearError() => LastError = null;

    public PlaceEntryDto? Find(Guid placeId) => Places.FirstOrDefault(p => p.Id == placeId);

    public IReadOnlyList<HousingShareEntryDto> FurnitureOf(Guid placeId) => _furniture.OwnShares.Where(s => s.PlaceId == placeId).ToList();

    public IReadOnlyList<HousingNpcScenario> ScenesOf(Guid placeId) => _sceneStore.AllScenes().Where(s => s.PlaceId == placeId).ToList();

    public IReadOnlyList<HousingScenarioEntryDto> ScenariosOf(Guid placeId) => _scenarios.OwnShares.Where(s => s.PlaceId == placeId).ToList();

    public IReadOnlyList<StageShareEntryDto> DecorsOf(Guid placeId) => _stages.OwnShares.Where(s => s.PlaceId == placeId).ToList();

    public PlaceStrays StraysFor(PlaceEntryDto place)
    {
        if (PlaceKey.From(place) is not { } key) return PlaceStrays.None;
        var strays = CollectStrays(automatic: false);
        var local = strays.TryGetValue(key.Area, out var here) ? here.ToRecord() : PlaceStrays.None;
        return local with { Decors = strays.TryGetValue(key, out var exact) ? exact.Decors : [] };
    }

    public Task RefreshAsync(CancellationToken ct = default) => TrackAsync(async () =>
    {
        int session = Volatile.Read(ref _session);
        bool loaded = false;
        await RunAsync(async () =>
        {
            loaded = await LoadAsync().ConfigureAwait(false);
            if (loaded) SyncScenes();
        }, keepSuccess: true).ConfigureAwait(false);
        if (!loaded) return;

        bool complete = await RefreshSharesAsync().ConfigureAwait(false);

        bool attached = false;
        await RunAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (session != _operationSession || !_apiController.IsConnected) return;
            AlignScenesWithShares();
            attached = await ImportExistingAsync(complete, ct).ConfigureAwait(false);
            await RefreshAudiencesAsync(ct).ConfigureAwait(false);
            SyncScenes();
        }, keepSuccess: true).ConfigureAwait(false);
        if (attached) await RefreshSharesAsync().ConfigureAwait(false);
        lock (_stateLock)
        {
            if (session == _session && !ct.IsCancellationRequested) IsLoaded = true;
        }
    });

    public async Task<PlaceEntryDto?> CreateAsync(PlaceKind kind, string name, LocationInfo location, StageLocationDto? stageLocation)
    {
        PlaceEntryDto? created = null;
        await RunAsync(async () =>
        {
            var draft = new PlaceEntryDto
            {
                Id = Guid.NewGuid(),
                Kind = kind,
                Name = PlaceTitleText.Typed(name),
                Location = kind == PlaceKind.Outdoor ? PlaceKey.OutdoorArea(location) ?? default : location,
                StageLocation = stageLocation,
                IsActive = true,
            };
            bool blocked = kind == PlaceKind.Outdoor && stageLocation == null && _dalamudUtil.IsInDuty;
            if (blocked || PlaceKey.From(draft) is not { } key || key.Kind != kind)
            {
                LastError = Loc.Get(kind == PlaceKind.Indoor ? "Places.Error.NeedIndoor" : "Places.Error.NeedOutdoor");
                return;
            }

            if (draft.Name.Length == 0) draft.Name = DefaultName(key);
            (draft.AllowedIndividuals, draft.AllowedSyncshells) = CurrentPairsAndSyncshells();
            created = await SaveAsync(draft).ConfigureAwait(false);
            if (created == null) return;
            if (kind == PlaceKind.Indoor) await ApplyActivationAsync(created).ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("Places.Success.Created"), PlaceTitleText.WithoutMark(created.Name));
        }).ConfigureAwait(false);
        return created;
    }

    public Task RenameAsync(Guid placeId, string name)
    {
        var renamed = PlaceTitleText.Split(PlaceTitleText.Typed(name));
        return renamed.Name.Length == 0
            ? Task.CompletedTask
            : UpdateAsync(placeId, p => p.Name = (PlaceTitleText.Split(p.Name) with { Region = renamed.Region, Name = renamed.Name }).Join(), null);
    }

    public Task SetTitleAsync(Guid placeId, PlaceTitleText title)
        => string.IsNullOrWhiteSpace(title.Name)
            ? Task.CompletedTask
            : UpdateAsync(placeId, p => p.Name = (title with { IsTitled = PlaceTitleText.IsMarked(p.Name) }).Join(), null, announce: true);

    public Task SetTitledAsync(Guid placeId, bool isTitled) => UpdateAsync(placeId, p =>
    {
        var title = PlaceTitleText.Split(p.Name);
        if (title.IsTitled) _lastTitles[placeId] = title;
        var last = _lastTitles.GetValueOrDefault(placeId, title);
        p.Name = (title with { IsTitled = isTitled, Transparency = last.Transparency, Seconds = last.Seconds }).Join();
    }, null);

    public Task SetActiveAsync(Guid placeId, bool active)
    {
        if (active) _stages.EndSilence(placeId);
        return UpdateAsync(placeId, p => p.IsActive = active, ApplyActivationAsync);
    }

    public Task SetElementEnabledAsync(Guid placeId, PlaceElement element, bool enabled)
    {
        if (enabled && element == PlaceElement.Decor) _stages.EndSilence(placeId);
        return UpdateAsync(placeId, p => SetElement(p, element, enabled), _ => ApplyHere());
    }

    public Task SetAudienceAsync(Guid placeId, PlaceAudience audience, IReadOnlyCollection<string> individuals, IReadOnlyCollection<string> syncshells)
        => UpdateAsync(placeId, p =>
        {
            p.Audience = audience;
            (p.AllowedIndividuals, p.AllowedSyncshells) = audience switch
            {
                PlaceAudience.PairsAndSyncshells => CurrentPairsAndSyncshells(),
                PlaceAudience.Chosen => ([.. individuals], [.. syncshells]),
                _ => ([], []),
            };
        }, null, announce: true);

    public bool SupportsCoEditing => Places.Any(p => p.AllowedEditors != null);

    public Task SetEditorsAsync(Guid placeId, IReadOnlyCollection<string> known, IReadOnlyCollection<string> editors, bool canEditNpcs, bool canEditDecors)
    {
        if (Find(placeId) is not { AllowedEditors: not null })
        {
            LastError = Loc.Get("Places.Error.CoEditingUnsupported");
            return Task.CompletedTask;
        }
        return TrackAsync(async () =>
        {
            await UpdateAsync(placeId, p =>
            {
                p.AllowedEditors = PlaceImportPolicy.MergeEditors(p.AllowedEditors ?? [], known, editors);
                p.EditorsCanEditNpcs = canEditNpcs;
                p.EditorsCanEditDecors = canEditDecors;
            }, null, announce: true, withEditors: true).ConfigureAwait(false);
            await RefreshSharesAsync().ConfigureAwait(false);
        });
    }

    public Task LeaveEditingAsync(Guid placeId) => TrackAsync(async () =>
    {
        bool left = false;
        await RunAsync(async () =>
        {
            left = await _apiController.PlaceLeaveEditing(placeId).ConfigureAwait(false);
            EnsureSameSession();
            if (left) LastSuccess = HubSuccess.For(Loc.Get("Places.Success.LeftEditing"));
            else LastError = Loc.Get(_apiController.CoEditingUnsupported ? "Places.Error.CoEditingUnsupported" : "Places.Error.LeaveEditingFailed");
        }).ConfigureAwait(false);
        if (left) await RefreshSharesAsync(announceRevoked: false).ConfigureAwait(false);
    });

    public Task DeleteAsync(Guid placeId) => TrackAsync(async () =>
    {
        bool deleted = false;
        await RunAsync(async () =>
        {
            if (Find(placeId) is not { } place) return;
            if (IsPublishing)
            {
                LastError = Loc.Get("Places.Error.Publishing");
                return;
            }

            var decors = DecorsOf(placeId).Select(d => d.Id).ToList();
            var published = ScenariosOf(placeId).Select(s => s.Id).ToList();
            if (!await _apiController.PlaceDelete(placeId).ConfigureAwait(false))
            {
                LastError = Loc.Get("Places.Error.DeleteFailed");
                return;
            }

            EnsureSameSession();
            deleted = true;
            SetPlaces(Places.Where(p => p.Id != placeId));
            var scenes = ScenesOf(placeId);
            bool visible = scenes.Any(IsInCurrentRoom);
            foreach (var scene in scenes) _sceneStore.RemoveScene(scene.Id);
            _stages.ForgetShares(decors);
            _scenarios.ForgetAuthors(published);
            if (visible) RefreshShownScenes();
            await ApplyHere().ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("Places.Success.Deleted"), PlaceTitleText.WithoutMark(place.Name));
        }).ConfigureAwait(false);
        if (deleted) await RefreshSharesAsync().ConfigureAwait(false);
    });

    public Task AdoptStraysAsync(Guid placeId) => TrackAsync(async () =>
    {
        bool attached = false;
        await RunAsync(async () =>
        {
            if (Find(placeId) is not { } place) return;
            attached = await AttachAsync(place, StraysFor(place)).ConfigureAwait(false);
            if (attached) await ApplyHere().ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (attached) await RefreshSharesAsync().ConfigureAwait(false);
    });

    public Task AssignSceneAsync(string sceneId, Guid placeId) => TrackAsync(async () =>
    {
        bool shared = false;
        await RunAsync(async () =>
        {
            if (Find(placeId) is not { } place || _sceneStore.GetScene(sceneId) is not { LinkedShareIsDelegated: false } scene) return;
            var share = OwnScenarioOf(scene);
            shared = share != null && share.PlaceId != placeId && PlaceImportPolicy.SharesArea(PlaceKey.From(share.Location), PlaceKey.From(place));
            if (shared && !await AttachToServerAsync(place, [], [share!.Id], []).ConfigureAwait(false)) return;
            scene.PlaceId = placeId;
            _npcService.PersistScenes();
            SyncScenes();
        }).ConfigureAwait(false);
        if (shared) await RefreshSharesAsync().ConfigureAwait(false);
    });

    public async Task MoveSceneHereAsync(string sceneId, Guid? placeId = null)
    {
        try
        {
            if (!await _npcService.ReassignSceneToCurrentAsync(sceneId).ConfigureAwait(false)) return;
            if (_sceneStore.GetScene(sceneId) is not { LinkedShareIsDelegated: false } scene) return;
            if (OwnScenarioOf(scene) is { } published && PlaceKey.From(published.Location) != PlaceKey.From(scene))
            {
                scene.LinkedShareId = string.Empty;
                scene.LinkedShareRevision = null;
                _npcService.PersistScenes();
            }

            if (placeId is { } known) await AssignSceneAsync(sceneId, known).ConfigureAwait(false);
            else await AttachSceneAsync(sceneId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Déplacement d'une scène vers le logement courant en échec");
        }
    }

    public async Task AttachSceneAsync(string sceneId)
    {
        try
        {
            if (!IsLoaded && IsSupported && _apiController.IsConnected) await RefreshAsync().ConfigureAwait(false);
            if (_sceneStore.GetScene(sceneId) is not { LinkedShareIsDelegated: false } scene || PlaceKey.From(scene) is not { } key) return;
            if (scene.PlaceId is { } current && Find(current) != null) return;

            if (PlaceImportPolicy.PlaceForScene(Places, key) is { } place) await AssignSceneAsync(sceneId, place.Id).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Rattachement d'une scène à son lieu en échec");
        }
    }

    public static bool IsElementEnabled(PlaceEntryDto place, PlaceElement element) => element switch
    {
        PlaceElement.Furniture => place.FurnitureEnabled,
        PlaceElement.Npc => place.NpcEnabled,
        _ => place.DecorEnabled,
    };

    private static void SetElement(PlaceEntryDto place, PlaceElement element, bool enabled)
    {
        switch (element)
        {
            case PlaceElement.Furniture: place.FurnitureEnabled = enabled; break;
            case PlaceElement.Npc: place.NpcEnabled = enabled; break;
            default: place.DecorEnabled = enabled; break;
        }
    }

    private Task UpdateAsync(Guid placeId, Action<PlaceEntryDto> change, Func<PlaceEntryDto, Task>? afterwards, bool announce = false, bool withEditors = false) => RunAsync(async () =>
    {
        if (withEditors && !await LoadAsync().ConfigureAwait(false)) return;
        if (Find(placeId) is not { } current)
        {
            if (withEditors) LastError = Loc.Get("Places.Error.SaveFailed");
            return;
        }
        var updated = Clone(current);
        change(updated);
        Replace(updated);
        var saved = await SaveAsync(updated, withEditors).ConfigureAwait(false);
        if (saved == null)
        {
            Replace(current);
            return;
        }

        if (afterwards != null) await afterwards(saved).ConfigureAwait(false);
        if (announce) LastSuccess = HubSuccess.For(Loc.Get("Places.Success.Updated"), PlaceTitleText.WithoutMark(saved.Name));
    });

    private async Task<bool> LoadAsync()
    {
        var places = await _apiController.PlaceGetOwn().ConfigureAwait(false);
        EnsureSameSession();
        if (places == null)
        {
            if (_apiController.PlacesUnsupported) IsSupported = false;
            else if (_apiController.IsConnected) LastError = Loc.Get("Places.Error.LoadFailed");
            Logger.LogDebug("Lecture des lieux indisponible");
            return false;
        }

        IsSupported = true;
        _fetched = true;
        SetPlaces(places.Where(p => p != null));
        return true;
    }

    private async Task<PlaceEntryDto?> SaveAsync(PlaceEntryDto place, bool withEditors = false)
    {
        var saved = await _apiController.PlaceSave(new PlaceSaveRequestDto
        {
            Id = place.Id,
            Kind = place.Kind,
            Name = place.Name,
            Location = place.Location,
            StageLocation = place.StageLocation,
            IsActive = place.IsActive,
            FurnitureEnabled = place.FurnitureEnabled,
            NpcEnabled = place.NpcEnabled,
            DecorEnabled = place.DecorEnabled,
            Audience = place.Audience,
            AllowedIndividuals = place.AllowedIndividuals ?? [],
            AllowedSyncshells = place.AllowedSyncshells ?? [],
            AllowedEditors = withEditors ? place.AllowedEditors : null,
            EditorsCanEditNpcs = withEditors ? place.EditorsCanEditNpcs : null,
            EditorsCanEditDecors = withEditors ? place.EditorsCanEditDecors : null,
        }).ConfigureAwait(false);
        if (saved == null)
        {
            LastError = Loc.Get("Places.Error.SaveFailed");
            EnsureSameSession();
            return null;
        }

        EnsureSameSession();
        Replace(saved);
        return saved;
    }

    private async Task ApplyActivationAsync(PlaceEntryDto place)
    {
        await DeactivateTwinsAsync(place).ConfigureAwait(false);
        await ApplyHere().ConfigureAwait(false);
    }

    private async Task DeactivateTwinsAsync(PlaceEntryDto place)
    {
        if (!place.IsActive || place.Kind != PlaceKind.Indoor || ActiveTwinsOf(place).Count == 0) return;

        await LoadAsync().ConfigureAwait(false);
        foreach (var twin in ActiveTwinsOf(place))
        {
            var updated = Clone(twin);
            updated.IsActive = false;
            if (await SaveAsync(updated).ConfigureAwait(false) == null) return;
        }
    }

    private List<PlaceEntryDto> ActiveTwinsOf(PlaceEntryDto place)
        => PlaceKey.From(place) is { } key
            ? Places.Where(p => p.Id != place.Id && p.IsActive && p.Kind == PlaceKind.Indoor && PlaceKey.From(p) == key).ToList()
            : [];

    private Task ApplyHere()
    {
        SyncScenes();
        Mediator.Publish(new PlacesChangedMessage());
        return Task.CompletedTask;
    }

    private void SyncScenes()
    {
        var byId = PlacesById();
        var changed = new List<HousingNpcScenario>();
        foreach (var scene in _sceneStore.AllScenes())
        {
            bool hidden = scene.HiddenByPlace;
            if (scene.PlaceId is not { } placeId) hidden = false;
            else if (byId.TryGetValue(placeId, out var place)) hidden = !place.IsActive || !place.NpcEnabled;
            if (scene.HiddenByPlace == hidden) continue;
            scene.HiddenByPlace = hidden;
            changed.Add(scene);
        }
        if (changed.Count == 0) return;

        _npcService.PersistScenes();
        if (changed.Exists(IsInCurrentRoom)) RefreshShownScenes();
    }

    private bool IsInCurrentRoom(HousingNpcScenario scene)
        => _npcService.ScenesForCurrentRoom().Exists(s => ReferenceEquals(s, scene));

    private void RefreshShownScenes()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _npcService.RefreshLocalScenesAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Actualisation des PNJ du lieu en échec");
            }
        });
    }

    private void AlignScenesWithShares()
    {
        var places = PlacesById();
        var scenarios = OwnScenariosById();
        bool changed = false;
        foreach (var scene in _sceneStore.AllScenes())
        {
            if (PlaceImportPolicy.PlaceFromShare(scene, scenarios, places) is not { } placeId) continue;
            scene.PlaceId = placeId;
            changed = true;
        }
        if (changed) _npcService.PersistScenes();
    }

    private Dictionary<Guid, PlaceEntryDto> PlacesById()
    {
        var byId = new Dictionary<Guid, PlaceEntryDto>();
        foreach (var place in Places) byId[place.Id] = place;
        return byId;
    }

    private Dictionary<Guid, HousingScenarioEntryDto> OwnScenariosById()
    {
        var byId = new Dictionary<Guid, HousingScenarioEntryDto>();
        foreach (var share in _scenarios.OwnShares) byId[share.Id] = share;
        return byId;
    }

    private HousingScenarioEntryDto? OwnScenarioOf(HousingNpcScenario scene)
        => PlaceImportPolicy.LinkedShareOf(scene) is { } linked ? _scenarios.OwnShares.FirstOrDefault(s => s.Id == linked) : null;

    private async Task<bool> ImportExistingAsync(bool complete, CancellationToken ct)
    {
        string uid = _apiController.UID;
        if (string.IsNullOrEmpty(uid)) return false;

        bool attached = false;
        foreach (var (key, strays) in CollectStrays(automatic: true)
            .OrderByDescending(g => g.Value.Decors.Count > 0)
            .ThenByDescending(g => g.Key == g.Key.Area)
            .ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (!await ImportGroupAsync(key, strays, uid, complete).ConfigureAwait(false)) continue;
            attached = true;
            Logger.LogInformation("Lieu repris : {Furniture} partage(s) de meubles, {Scenes} scène(s), {Decors} décor(s)",
                strays.Furniture.Count, strays.Scenes.Count, strays.Decors.Count);
        }
        return attached;
    }

    private async Task<bool> ImportGroupAsync(PlaceKey key, StrayGroup strays, string uid, bool complete)
    {
        var content = strays.ToRecord();
        var existing = PlaceImportPolicy.PlacesAt(Places, key);
        if (existing.Count > 0)
            return existing.Find(p => PlaceImportPolicy.CanComplete(p, uid)) is { } known && await AttachAsync(known, content).ConfigureAwait(false);

        bool joined = false;
        var neighbours = PlaceImportPolicy.PlacesSharing(Places, key);
        if (neighbours.Count > 0)
        {
            var decors = content.Decors;
            content = content with { Decors = [] };
            joined = neighbours.Find(p => PlaceImportPolicy.CanComplete(p, uid)) is { } neighbour && await AttachAsync(neighbour, content).ConfigureAwait(false);
            content = PlaceStrays.None with { Decors = decors };
            if (content.IsEmpty) return joined;
        }

        string? title = complete ? PlaceImportPolicy.NameFrom(content, PublishedScenesOf(content, key), GenericTitles) : null;
        var place = await SaveImportedAsync(key, strays, title ?? DefaultName(key), uid).ConfigureAwait(false);
        return (place != null && await AttachAsync(place, content).ConfigureAwait(false)) || joined;
    }

    private async Task<PlaceEntryDto?> SaveImportedAsync(PlaceKey key, StrayGroup strays, string name, string uid)
    {
        var draft = new PlaceEntryDto
        {
            Id = key.ToLegacyPlaceId(uid),
            Kind = key.Kind,
            Name = name,
            Location = strays.Location,
            StageLocation = strays.StageLocation,
            IsActive = true,
            Audience = PlaceAudience.AsPublished,
        };
        var saved = await SaveAsync(draft).ConfigureAwait(false);
        if (saved != null || !await LoadAsync().ConfigureAwait(false)) return saved;

        saved = Places.FirstOrDefault(p => PlaceKey.From(p) == key);
        if (saved == null)
        {
            draft.Id = Guid.NewGuid();
            saved = await SaveAsync(draft).ConfigureAwait(false);
        }
        if (saved != null) LastError = null;
        return saved;
    }

    private async Task<bool> AttachAsync(PlaceEntryDto place, PlaceStrays strays)
    {
        if (strays.IsEmpty) return false;

        var scenarioIds = PublishedScenesOf(strays, PlaceKey.From(place)).Select(s => s.Id).ToList();
        if (!await AttachToServerAsync(place, strays.Furniture.Select(s => s.Id).ToList(), scenarioIds,
                strays.Decors.Select(s => s.Id).ToList()).ConfigureAwait(false))
            return false;

        foreach (var scene in strays.Scenes) scene.PlaceId = place.Id;
        if (strays.Scenes.Count > 0) _npcService.PersistScenes();
        return true;
    }

    private List<HousingScenarioEntryDto> PublishedScenesOf(PlaceStrays strays, PlaceKey? key)
        => strays.Scenes
            .Select(OwnScenarioOf)
            .OfType<HousingScenarioEntryDto>()
            .Where(s => PlaceImportPolicy.SharesArea(PlaceKey.From(s.Location), key))
            .Concat(strays.Scenarios)
            .DistinctBy(s => s.Id)
            .ToList();

    private async Task<bool> AttachToServerAsync(PlaceEntryDto place, List<Guid> furniture, List<Guid> scenarios, List<Guid> decors)
    {
        if (furniture.Count + scenarios.Count + decors.Count == 0) return true;

        bool attached = await _apiController.PlaceAttachShares(new PlaceAttachRequestDto
        {
            PlaceId = place.Id,
            HousingShareIds = furniture,
            HousingScenarioIds = scenarios,
            StageShareIds = decors,
        }).ConfigureAwait(false);
        if (!attached) LastError = Loc.Get("Places.Error.SaveFailed");
        EnsureSameSession();
        return attached;
    }

    private async Task<bool> RefreshSharesAsync(bool announceRevoked = true)
    {
        bool furniture = await _furniture.RefreshSilentlyAsync().ConfigureAwait(false);
        bool scenarios = await _scenarios.RefreshSilentlyAsync(announceRevoked).ConfigureAwait(false);
        bool stages = await _stages.RefreshSilentlyAsync(announceRevoked).ConfigureAwait(false);
        return furniture && scenarios && stages;
    }

    private async Task RefreshAudiencesAsync(CancellationToken ct)
    {
        if (!_pairsReady) return;
        var (individuals, syncshells) = CurrentPairsAndSyncshells();

        foreach (var place in OutdatedAudiences(individuals, syncshells))
        {
            ct.ThrowIfCancellationRequested();
            var updated = Clone(place);
            updated.AllowedIndividuals = individuals;
            updated.AllowedSyncshells = syncshells;
            if (await SaveAsync(updated).ConfigureAwait(false) == null) return;
        }
    }

    private List<PlaceEntryDto> OutdatedAudiences(List<string> individuals, List<string> syncshells)
        => Places.Where(p => p.Audience == PlaceAudience.PairsAndSyncshells
            && !(SameSet(p.AllowedIndividuals, individuals) && SameSet(p.AllowedSyncshells, syncshells))).ToList();

    private void OnConnected()
    {
        _pairsReady = true;
        ScheduleAudienceSync(Random.Shared.Next(2000, 8000));
    }

    private void OnPairListChanged()
    {
        if (_pairsReady && IsSupported) ScheduleAudienceSync(PairChangeDelayMs + Random.Shared.Next(0, 5000));
    }

    private void ScheduleAudienceSync(int delayMs)
    {
        int session = Volatile.Read(ref _session);
        if (Interlocked.Exchange(ref _audienceSyncSession, session) == session) return;

        var token = _lifetime.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                Interlocked.CompareExchange(ref _audienceSyncSession, NoSyncPlanned, session);
                if (session == Volatile.Read(ref _session)) await SyncAudiencesAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Logger.LogTrace("Mise à jour des accès des lieux interrompue");
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Mise à jour des accès des lieux en échec");
            }
        }, CancellationToken.None);
    }

    private async Task SyncAudiencesAsync(CancellationToken ct)
    {
        if (!_apiController.IsConnected || !_pairsReady) return;
        if (_fetched)
        {
            var (individuals, syncshells) = CurrentPairsAndSyncshells();
            if (OutdatedAudiences(individuals, syncshells).Count == 0) return;
        }

        await RunAsync(async () =>
        {
            if (!await LoadAsync().ConfigureAwait(false)) return;
            await RefreshAudiencesAsync(ct).ConfigureAwait(false);
            SyncScenes();
        }, keepSuccess: true).ConfigureAwait(false);
        LastError = null;
        if (!_fetched && IsSupported && _apiController.IsConnected && _fetchRetries++ < MaxFetchRetries) ScheduleAudienceSync(Random.Shared.Next(15000, 30000));
    }

    private Dictionary<PlaceKey, StrayGroup> CollectStrays(bool automatic)
    {
        var groups = new Dictionary<PlaceKey, StrayGroup>();
        var known = Places.Select(p => p.Id).ToHashSet();
        var ownScenarios = OwnScenariosById();
        var linked = new HashSet<Guid>();

        foreach (var share in _furniture.OwnShares.Where(s => s.PlaceId == null))
        {
            if (PlaceKey.From(share.Location) is not { } key) continue;
            var group = Group(key.Area);
            group.Location = share.Location;
            group.Furniture.Add(share);
        }
        foreach (var scene in _sceneStore.AllScenes().Where(s => PlaceImportPolicy.IsStray(s, known) && (!automatic || PlaceImportPolicy.CanImport(s, ownScenarios))))
        {
            if (PlaceKey.From(scene) is not { } key) continue;
            var group = Group(key.Area);
            group.Location = ToLocation(scene);
            group.Scenes.Add(scene);
            if (PlaceImportPolicy.LinkedShareOf(scene) is { } shareId) linked.Add(shareId);
        }
        foreach (var share in ownScenarios.Values.Where(s => s.PlaceId == null && !linked.Contains(s.Id)))
        {
            if (PlaceKey.From(share.Location) is not { } key) continue;
            var group = Group(key.Area);
            group.Location = share.Location;
            group.Scenarios.Add(share);
        }
        foreach (var share in _stages.OwnShares.Where(s => s.PlaceId == null))
        {
            if (PlaceKey.From(share.Location) is not { } key) continue;
            var group = Group(key);
            group.StageLocation = share.Location;
            group.Decors.Add(share);
        }
        return groups;

        StrayGroup Group(PlaceKey key)
        {
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = new StrayGroup();
            return group;
        }
    }

    private static LocationInfo ToLocation(HousingNpcScenario scene) => new()
    {
        ServerId = scene.ServerId,
        TerritoryId = scene.TerritoryId,
        WardId = scene.WardId,
        DivisionId = scene.DivisionId,
        HouseId = scene.HouseId,
        RoomId = scene.RoomId,
    };

    public string DescribeKey(PlaceKey key)
    {
        string district = _dalamudUtil.TerritoryData.Value.TryGetValue(key.District, out string? territory) && !string.IsNullOrWhiteSpace(territory)
            ? territory
            : string.Empty;
        string address = DefaultName(key);
        string described = district.Length == 0 || string.Equals(district, address, StringComparison.Ordinal) ? address : district + " · " + address;
        return Places.Any(p => PlaceKey.From(p) is { } other && other.World != key.World)
            && _dalamudUtil.WorldData.Value.TryGetValue((ushort)key.World, out string? world)
            ? described + " · " + world
            : described;
    }

    private static string[] GenericTitles => [HousingNpcScenario.DefaultTitle, Loc.Get("HousingNpc.Editor.NewScene")];

    public string DefaultName(PlaceKey key)
    {
        if (key.Kind == PlaceKind.Outdoor && key.Ward <= 0)
            return _dalamudUtil.TerritoryData.Value.TryGetValue(key.District, out string? territory) && !string.IsNullOrWhiteSpace(territory)
                ? territory
                : Loc.Get("Places.DefaultName.Outdoor");
        if (key.Kind == PlaceKind.Outdoor && key.OutdoorPlot > 0) return Loc.Get("Places.DefaultName.Plot", key.Ward, key.OutdoorPlot);
        if (key.Kind == PlaceKind.Outdoor) return InDivision(key, Loc.Get("Places.DefaultName.Ward", key.Ward));
        if (key.IsApartment) return InDivision(key, Loc.Get("Places.DefaultName.Apartment", key.Ward, key.Room));
        return key.Room > 0 ? Loc.Get("Places.DefaultName.Room", key.Ward, key.House, key.Room) : Loc.Get("Places.DefaultName.House", key.Ward, key.House);
    }

    private static string InDivision(PlaceKey key, string address)
        => key.IsSubdivision ? Loc.Get("Places.DefaultName.Subdivision", address) : address;

    public (List<string> Individuals, List<string> Syncshells) PublishAccessOf(PlaceEntryDto place, IReadOnlyList<string>? individuals, IReadOnlyList<string>? syncshells)
        => place.Audience switch
        {
            PlaceAudience.Everyone => ([], []),
            PlaceAudience.Chosen => ([.. place.AllowedIndividuals], [.. place.AllowedSyncshells]),
            PlaceAudience.AsPublished when individuals != null && syncshells != null => ([.. individuals], [.. syncshells]),
            _ => CurrentPairsAndSyncshells(),
        };

    private (List<string> Individuals, List<string> Syncshells) CurrentPairsAndSyncshells()
        => (_pairManager.DirectPairs.Select(p => p.UserData.UID).ToList(), _pairManager.Groups.Values.Select(g => g.GID).ToList());

    private static bool SameSet(IReadOnlyCollection<string>? left, IReadOnlyCollection<string> right)
        => new HashSet<string>(left ?? [], StringComparer.OrdinalIgnoreCase).SetEquals(right);

    private static PlaceEntryDto Clone(PlaceEntryDto place) => new()
    {
        Id = place.Id,
        Kind = place.Kind,
        Name = place.Name,
        Location = place.Location,
        StageLocation = place.StageLocation,
        IsActive = place.IsActive,
        FurnitureEnabled = place.FurnitureEnabled,
        NpcEnabled = place.NpcEnabled,
        DecorEnabled = place.DecorEnabled,
        Audience = place.Audience,
        AllowedIndividuals = [.. place.AllowedIndividuals ?? []],
        AllowedSyncshells = [.. place.AllowedSyncshells ?? []],
        AllowedEditors = place.AllowedEditors == null ? null : [.. place.AllowedEditors],
        EditorsCanEditNpcs = place.EditorsCanEditNpcs,
        EditorsCanEditDecors = place.EditorsCanEditDecors,
        CreatedUtc = place.CreatedUtc,
        UpdatedUtc = place.UpdatedUtc,
    };

    private void Replace(PlaceEntryDto place)
    {
        lock (_stateLock)
        {
            var list = _places.ToList();
            int index = list.FindIndex(p => p.Id == place.Id);
            if (index >= 0) list[index] = place;
            else list.Add(place);
            _places = list;
        }
    }

    private void SetPlaces(IEnumerable<PlaceEntryDto> places)
    {
        var list = places.ToList();
        lock (_stateLock) _places = list;
    }

    private void Reset()
    {
        lock (_stateLock)
        {
            _session++;
            _places = [];
            _fetched = false;
            _fetchRetries = 0;
            IsLoaded = false;
        }
        _pairsReady = false;
        IsSupported = true;
        LastError = null;
    }

    private void EnsureSameSession()
    {
        if (_operationSession != Volatile.Read(ref _session)) throw new OperationCanceledException("Connexion renouvelée pendant l'opération");
    }

    private async Task TrackAsync(Func<Task> operation)
    {
        Interlocked.Increment(ref _pending);
        try
        {
            await operation().ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref _pending); }
    }

    private Task RunAsync(Func<Task> operation, bool keepSuccess = false) => TrackAsync(async () =>
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _operationSession = Volatile.Read(ref _session);
                LastError = null;
                if (!keepSuccess) LastSuccess = null;
                await operation().ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException ex)
        {
            Logger.LogTrace(ex, "Opération sur les lieux annulée");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Opération sur les lieux en échec");
            LastError = Loc.Get("Places.Error.SaveFailed");
        }
    });

    private sealed class StrayGroup
    {
        public LocationInfo Location { get; set; }
        public StageLocationDto? StageLocation { get; set; }
        public List<HousingShareEntryDto> Furniture { get; } = [];
        public List<HousingNpcScenario> Scenes { get; } = [];
        public List<StageShareEntryDto> Decors { get; } = [];
        public List<HousingScenarioEntryDto> Scenarios { get; } = [];
        public PlaceStrays ToRecord() => new(Furniture, Scenes, Decors) { Scenarios = Scenarios };
    }
}
