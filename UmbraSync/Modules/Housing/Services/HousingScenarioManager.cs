using MessagePack;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.FileCache;
using UmbraSync.MareConfiguration;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.WebAPI.Files;

namespace UmbraSync.Modules.Housing.Services;

/// <summary>
/// Manager du partage de scénarios NPC custom via housing share.
/// </summary>
public sealed partial class HousingScenarioManager : IDisposable, IMediatorSubscriber
{
    private const byte PayloadVersionV1 = 0x01;
    private const byte PayloadVersionV2 = 0x02;
    private const string UnavailableError = "HousingScenario.Error.Unavailable";

    private readonly ILogger<HousingScenarioManager> _logger;
    private readonly ApiController _apiController;
    private readonly MareMediator _mediator;
    private readonly HousingNpcScenarioService _npcService;
    private readonly UmbraConfigService _configService;
    private readonly FileUploadManager _fileUploadManager;
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private readonly SemaphoreSlim _publishSemaphore = new(1, 1);
    private readonly LocalShareOffers<HousingScenarioEntryDto> _offers = new(s => s.Id);
    private volatile IReadOnlyList<HousingScenarioEntryDto> _ownShares = Array.Empty<HousingScenarioEntryDto>();
    private volatile IReadOnlyList<HousingScenarioEntryDto> _editableSharesHere = Array.Empty<HousingScenarioEntryDto>();
    private volatile IReadOnlyList<HousingScenarioEntryDto> _delegatedToMe = Array.Empty<HousingScenarioEntryDto>();
    private IReadOnlyList<Vector3> _appliedSpots = [];
    private Task? _currentTask;
    private int _publishing;
    private CancellationTokenSource? _cleanupDelayCts;
    private Guid? _lastOwnerReminderShareId;
    private volatile bool _hasReadOwnShares;
    private static readonly TimeSpan PreparedSharesLifetime = TimeSpan.FromSeconds(30);
    private readonly HousingLoadTracker _loadTracker;
    private readonly NpcSceneFileResolver _sceneFiles;
    private readonly HousingContentCache _sceneCache;
    private readonly ArrivalConsent _consent;
    private readonly FileCacheManager _fileCacheManager;
    private readonly NpcTextureLightener _textureLightener;
    private readonly HousingGroundService _ground;
    private readonly VisitSwitches _switches;
    private volatile bool _disposed;
    private PreparedShares? _preparedShares;
    private HousingLoadTracker.Operation? _pendingLoad;

    private sealed record PreparedShares(LocationInfo Location, List<HousingScenarioEntryDto> Shares, DateTime FetchedUtc);
    private sealed record EditedShare(Guid Id, LocationInfo Location, string Description, List<string> Individuals, List<string> Syncshells, List<string>? Editors, IReadOnlyList<Vector3>? Published);
    private sealed record LoadedScene(HousingNpcScenario Scene, IReadOnlyDictionary<string, string> Files);

    private sealed record SceneRead(HousingNpcScenario? Scene, HousingContentCache.Entry? Content, string? Error);

    public HousingScenarioManager(
        ILogger<HousingScenarioManager> logger,
        ApiController apiController,
        MareMediator mediator,
        HousingNpcScenarioService npcService,
        UmbraConfigService configService,
        FileUploadManager fileUploadManager,
        HousingLoads loads,
        NpcSceneFileResolver sceneFiles,
        HousingContentStore contentStore,
        ArrivalConsent consent,
        FileCacheManager fileCacheManager,
        NpcTextureLightener textureLightener,
        HousingGroundService ground,
        VisitSwitches switches)
    {
        _ground = ground;
        _switches = switches;
        _logger = logger;
        _apiController = apiController;
        _mediator = mediator;
        _npcService = npcService;
        _configService = configService;
        _fileUploadManager = fileUploadManager;
        _loadTracker = loads.Npc;
        _sceneFiles = sceneFiles;
        _consent = consent;
        _fileCacheManager = fileCacheManager;
        _textureLightener = textureLightener;
        _sceneCache = new HousingContentCache(contentStore, "npc");

        _mediator.Subscribe<ConnectedMessage>(this, msg =>
        {
            _ = UseAccountAsync();
            _ = RefreshDelegationsOnConnectAsync();
        });
    }


    private async Task UseAccountAsync()
    {
        try
        {
            await _npcService.UseAccountAsync(_apiController.AccountScope).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Affichage des copies de PNJ du compte connecté échoué");
        }
    }

    public void KeepDelegationsFresh()
    {
        if (!_apiController.IsConnected || IsBusy || !_delegationsRefresh.IsCompleted || Environment.TickCount64 - Interlocked.Read(ref _delegationsReadAt) < DelegationsLifetimeMs) return;
        Interlocked.Exchange(ref _delegationsReadAt, Environment.TickCount64);
        _delegationsRefresh = RefreshSilentlyAsync();
    }

    private async Task RefreshDelegationsOnConnectAsync()
    {
        try
        {
            await Task.Delay(Random.Shared.Next(2000, 8000)).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rafraîchissement des scénarios à la connexion échoué");
        }
    }

    public MareMediator Mediator => _mediator;

    private const long DelegationsLifetimeMs = 60_000;
    private long _delegationsReadAt = -DelegationsLifetimeMs;
    private Task _delegationsRefresh = Task.CompletedTask;

    public IReadOnlyList<HousingScenarioEntryDto> OwnShares => _ownShares;
    public IReadOnlyList<HousingScenarioEntryDto> DelegatedToMe => _delegatedToMe;
    public bool DelegationQuerySupported { get; private set; }
    public bool IsBusy => Volatile.Read(ref _publishing) > 0 || IsOperating;
    public bool IsOperating => _currentTask is { IsCompleted: false };
    private string? _lastError;
    public string? LastError
    {
        get => _lastError;
        private set
        {
            _lastError = value;
            PublishAnyway = null;
        }
    }

    public Func<Task>? PublishAnyway { get; private set; }
    private string? _refusedSceneId;
    private Func<Task>? _publication;
    private string? _acceptedProblem;
    public bool CanPublishAnyway(string sceneId) => PublishAnyway != null && string.Equals(_refusedSceneId, sceneId, StringComparison.Ordinal);
    public Guid? ConflictShareId { get; private set; }
    public HubSuccess? LastSuccess { get; private set; }
    public string? ProgressStatus { get; private set; }
    public float ProgressPercent { get; private set; }
    public bool IsApplied { get; private set; }
    public Guid? AppliedShareId { get; private set; }
    private int? _appliedRevision;
    public string? AppliedShareOwnerUid { get; private set; }
    public LocationInfo? AppliedLocation { get; private set; }
    public void ClearError() => LastError = null;
    public IReadOnlyList<HousingScenarioEntryDto> AvailableHere => _offers.Available;

    public Task PublishAsync(LocationInfo location, HousingNpcScenario scene, string description,
        List<string> allowedIndividuals, List<string> allowedSyncshells, List<string>? allowedEditors = null,
        bool overwriteRemote = false, Guid? placeId = null)
    {
        return RunPublication(async () =>
        {
            if (RefuseInSession(PlaceImportPolicy.LinkedShareOf(scene))) return;
            bool isUpToDate = false;
            await RunOperation(async () => isUpToDate = await CheckOwnSharesAsync(location).ConfigureAwait(false)).ConfigureAwait(false);
            if (!isUpToDate || IsPublishedElsewhere(scene, LocalSharePolicy.PublishAddress(location) ?? location) || (!IsPublished(scene) && await IsCreationRefusedAsync(location).ConfigureAwait(false))
                || await PrepareNpcsAsync(location, scene).ConfigureAwait(false) is not { } npcs) return;

            await RunOperation(async () =>
            {
                Guid? existingShareId = null;
                int? baseRevision = null;

                if (Guid.TryParseExact(scene.LinkedShareId, "N", out var linked)
                    && (_ownShares.Any(s => s.Id == linked) || FindEditable(linked) != null))
                {
                    existingShareId = linked;
                    // Sans révision de référence, le serveur ne vérifie rien : c'est l'écrasement assumé.
                    baseRevision = overwriteRemote ? null : scene.LinkedShareRevision;
                }

                await PublishInternalAsync(location, scene, npcs, description, allowedIndividuals, allowedSyncshells,
                    allowedEditors, existingShareId, baseRevision, scene, placeId: placeId).ConfigureAwait(false);
            }).ConfigureAwait(false);
        });
    }

    private HashSet<Guid> OwnSharesAt(LocationInfo location)
        => [.. _ownShares.Where(s => LocationMatches(s.Location, location)).Select(s => s.Id)];

    private async Task<bool> CheckOwnSharesAsync(LocationInfo location)
    {
        location = LocalSharePolicy.PublishAddress(location) ?? location;
        var known = OwnSharesAt(location);
        if (!await InternalRefreshAsync().ConfigureAwait(false))
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.NoAnswer");
            return false;
        }
        if (known.SetEquals(OwnSharesAt(location))) return true;
        LastError = Localization.Loc.Get("Places.Error.SharesChanged");
        return false;
    }

    private LocationInfo? CheckPublishable(LocationInfo location, HousingNpcScenario scene)
    {
        if (scene.Entries.Count == 0)
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.EmptyScene");
            _logger.LogWarning("Publish refusé : scène vide");
            return null;
        }

        if (LocalSharePolicy.PublishAddress(location) is { } address) return address;
        LastError = Localization.Loc.Get("HousingNpc.Notif.NoPlace");
        return null;
    }

    private bool IsPublished(HousingNpcScenario scene)
        => PlaceImportPolicy.LinkedShareOf(scene) is { } linked && (_ownShares.Any(s => s.Id == linked) || FindEditable(linked) != null);

    private bool IsPublishedElsewhere(HousingNpcScenario scene, LocationInfo location)
    {
        if (PlaceImportPolicy.LinkedShareOf(scene) is not { } linked || _ownShares.FirstOrDefault(s => s.Id == linked) is not { } own) return false;
        if (PlaceKey.From(own.Location) is not { } publishedAt || (IsThere(PlaceKey.From(location)) && IsThere(PlaceKey.From(scene)))) return false;
        LastError = Localization.Loc.Get("HousingScenario.Error.OtherAddress");
        return true;

        bool IsThere(PlaceKey? place) => place is not { } wanted || publishedAt == wanted || HousingGroundService.IsInWard(publishedAt, wanted);
    }

    public void ForgetAuthors(IReadOnlyCollection<Guid> shareIds) => ShareAuthors.Forget(_configService, shareIds);

    private async Task<bool> IsCreationRefusedAsync(LocationInfo location)
    {
        var place = PlaceKey.From(LocalSharePolicy.PublishAddress(location) ?? location);
        if (await _ground.FindCreationRefusalAsync(place, "Places.Ui.Npc.NotHere", "Places.Ui.Npc.NotOwner").ConfigureAwait(false) is not { } refusal) return false;
        LastError = refusal;
        return true;
    }

    private Func<Task<IReadOnlyList<Vector3>?>>? AuthorSpotsOf(HousingNpcScenario scene, LocationInfo address)
    {
        if (scene.LinkedShareIsDelegated || PlaceImportPolicy.LinkedShareOf(scene) is not { } linked) return null;
        if (_ownShares.FirstOrDefault(s => s.Id == linked) is not { } own || PlaceKey.From(own.Location)?.Area != PlaceKey.From(address)?.Area) return null;
        return async () => (await ReadSceneAsync(own, CancellationToken.None).ConfigureAwait(false)).Scene is { } online ? [.. online.Entries.SelectMany(StageNpcTransform.Route)] : null;
    }

    public string AuthorOf(Guid shareId) => ShareAuthors.Of(_configService, shareId);

    private async Task<bool> IsWithinGroundAsync(LocationInfo address, HousingNpcScenario scene, IReadOnlyList<Vector3>? published, IEnumerable<HousingNpcEntry>? entries = null)
    {
        List<GroundElement> elements = [.. (entries ?? scene.Entries.ToArray()).Select(StageNpcTransform.ToGround)];
        if (await _ground.FindProblemAsync(PlaceKey.From(address), elements,
                scene.LinkedShareIsDelegated ? "HousingScenario.Error.TooFar.Edited" : null, published, acceptedProblem: _acceptedProblem,
                readAuthorSpots: AuthorSpotsOf(scene, address), shareId: PlaceImportPolicy.LinkedShareOf(scene) ?? Guid.Empty).ConfigureAwait(false) is not { } problem) return true;
        LastError = problem.Message;
        if (problem.CanOverride && _publication is { } publication)
        {
            _refusedSceneId = scene.Id;
            PublishAnyway = () => RunPublication(publication, problem.Message);
        }
        return false;
    }

    private async Task<LightNpcs?> PrepareNpcsAsync(LocationInfo location, HousingNpcScenario scene, IReadOnlyList<Vector3>? published = null)
    {
        if (CheckPublishable(location, scene) is not { } address || !await IsWithinGroundAsync(address, scene, published).ConfigureAwait(false)) return null;

        ReportProgress(Localization.Loc.Get("DecorNpc.Progress.Preparing"), 0f);
        return await LightenAsync(scene, previous: null).ConfigureAwait(false);
    }

    private Task<LightNpcs> LightenAsync(HousingNpcScenario scene, LightNpcs? previous)
        => _textureLightener.LightenAsync([.. scene.Entries], scene.LightTextures, playerOnly: false,
            p => ReportProgress(Localization.Loc.Get("DecorNpc.Progress.Textures", p.Done, p.Total), (float)p.Done / p.Total),
            CancellationToken.None, previous);

    private async Task<bool> UploadNpcFilesAsync(HashSet<string> modHashes)
    {
        ReportProgress(Localization.Loc.Get("DecorNpc.Progress.Uploading"), 0f);
        if (await SendNpcFilesAsync(modHashes, CancellationToken.None).ConfigureAwait(false) is not { } refusal) return true;
        LastError = refusal;
        return false;
    }

    private async Task<string?> SendNpcFilesAsync(HashSet<string> modHashes, CancellationToken token)
    {
        var presentLocally = modHashes.Where(h => _fileCacheManager.GetFileCacheByHash(h) != null).ToList();
        if (presentLocally.Count < modHashes.Count)
            _logger.LogWarning("{Count} fichier(s) de mod introuvable(s) localement à l'upload", modHashes.Count - presentLocally.Count);
        if (presentLocally.Count == 0) return null;

        _logger.LogInformation("Publication : upload de {Count} fichier(s) de mod PNJ", presentLocally.Count);
        var uploadProgress = new Progress<string>(status => _logger.LogDebug("Upload mods PNJ : {Status}", status));
        var notSent = await _fileUploadManager.UploadFiles(presentLocally, uploadProgress, token).ConfigureAwait(false);
        int oversizedCount = notSent.Count(_fileUploadManager.IsOversizedUpload);
        if (oversizedCount > 0)
        {
            _logger.LogWarning("Publication annulée : {Count} fichier(s) de mod trop volumineux", oversizedCount);
            return Localization.Loc.Get("HousingScenario.Error.OversizedFiles", oversizedCount);
        }

        if (notSent.Count > 0)
            _logger.LogWarning("{Count} fichier(s) de mod PNJ non envoyé(s)", notSent.Count);
        return null;
    }

    private async Task PublishInternalAsync(LocationInfo location, HousingNpcScenario scene, LightNpcs npcs, string description,
        List<string> allowedIndividuals, List<string> allowedSyncshells, List<string>? allowedEditors = null,
        Guid? existingShareId = null, int? baseContentRevision = null, HousingNpcScenario? workingCopy = null,
        Guid? placeId = null, IReadOnlyList<Vector3>? published = null)
    {
        if (CheckPublishable(location, scene) is not { } address) return;
        if (!await IsWithinGroundAsync(address, scene, published).ConfigureAwait(false)) return;
        location = address;
        string? author = existingShareId == null ? await _ground.GetCharacterNameAsync().ConfigureAwait(false) : null;

        var sent = new HashSet<string>(StringComparer.Ordinal);
        string fingerprint, sentFingerprint;
        while (true)
        {
            fingerprint = SceneEdits.FingerprintOf(scene);
            sentFingerprint = SceneEdits.ContentOf(scene.Entries);
            npcs = await LightenAsync(scene, npcs).ConfigureAwait(false);
            var toSend = CollectModHashes(npcs.Entries);
            toSend.ExceptWith(sent);
            if (toSend.Count == 0) break;
            if (!await UploadNpcFilesAsync(toSend).ConfigureAwait(false)) return;
            sent.UnionWith(toSend);
        }
        if (!await IsWithinGroundAsync(address, scene, published, npcs.Entries).ConfigureAwait(false)) return;

        ReportProgress(Localization.Loc.Get("Stages.Progress.Publishing"), 0f);
        string sceneJson = SerializeSceneForShare(scene, npcs);

        var shareId = existingShareId ?? Guid.NewGuid();
        var uploadDto = new HousingScenarioUploadRequestDto
        {
            ShareId = shareId,
            Location = location,
            Description = description,
            AllowedIndividuals = allowedIndividuals,
            AllowedSyncshells = allowedSyncshells,
            AllowedEditors = allowedEditors ?? new List<string>(),
            BaseContentRevision = baseContentRevision,
            IsDelegated = existingShareId != null && scene.LinkedShareIsDelegated && !_ownShares.Any(s => s.Id == shareId),
            PlaceId = scene.LinkedShareIsDelegated ? null : placeId ?? scene.PlaceId ?? _ownShares.FirstOrDefault(s => s.Id == shareId)?.PlaceId,
        };

        Seal(uploadDto, sceneJson);
        var result = await _apiController.HousingScenarioUpload(uploadDto).ConfigureAwait(false);

        if (result?.Status == HousingScenarioUploadStatus.Conflict)
        {
            _logger.LogWarning("Republication du scénario {ShareId} refusée : révision locale {Local}, révision serveur {Remote}",
                shareId, baseContentRevision, result.ContentRevision);

            await InternalRefreshAsync().ConfigureAwait(false);
            LastError = Localization.Loc.Get("HousingScenario.Error.Conflict");
            ConflictShareId = shareId;
            return;
        }

        if (result?.Status == HousingScenarioUploadStatus.Forbidden)
        {
            LastError = Localization.Loc.Get(uploadDto.IsDelegated || _ownShares.Any(s => s.Id == shareId) ? "HousingScenario.Error.Forbidden" : "Places.Error.ServerLimit");
            _logger.LogWarning("Publication du scénario {ShareId} refusée par le serveur", shareId);
            return;
        }
        
        if (result?.Status == HousingScenarioUploadStatus.NotFound)
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.NotFound");
            _logger.LogWarning("Publication du scénario {ShareId} refusée : partage introuvable", shareId);
            if (uploadDto.IsDelegated) return;
            _npcService.UnlinkShare(shareId);
            await InternalRefreshAsync().ConfigureAwait(false);
            return;
        }

        if (result is not { Status: HousingScenarioUploadStatus.Success })
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.NoAnswer");
            _logger.LogWarning("Publication du scénario {ShareId} sans réponse exploitable du serveur", shareId);
            return;
        }

        ShareAuthors.Remember(_configService, shareId, author);

        if (workingCopy != null)
        {
            workingCopy.LinkedShareId = shareId.ToString("N");
            workingCopy.LinkedShareRevision = result.ContentRevision;
            if (!workingCopy.LinkedShareIsDelegated && uploadDto.PlaceId is { } publishedPlaceId) workingCopy.PlaceId = publishedPlaceId;
            _npcService.MarkScenePublished(workingCopy, fingerprint, sentFingerprint, ParseScene(sceneJson, shareId).Scene is { } sentScene ? SceneEdits.ContentOf(sentScene.Entries) : null);
            if (existingShareId == null && !workingCopy.Enabled && _npcService.OwnTurnedOnAt(location, workingCopy.Id, includeHidden: workingCopy.HiddenByPlace).Count == 0) await _npcService.ShowOnlyAsync(workingCopy.Id).ConfigureAwait(false);
        }

        await InternalRefreshAsync().ConfigureAwait(false);
        if (uploadDto.IsDelegated && _consent.WasAccepted(shareId) && FindEditable(shareId) is { } sentBack)
        {
            _consent.Accept(shareId, ModifiedUtcOf(sentBack));
            _mediator.Publish(new HousingScenarioSyncPreferenceChangedMessage());
        }

        LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Published"), description);
        _logger.LogInformation("Scénario {ShareId} publié pour la location S{Server}:W{Ward}:H{House}",
            shareId, location.ServerId, location.WardId, location.HouseId);

        _mediator.Publish(new HousingScenarioPublishedMessage(shareId, location));
    }

    /// <summary>
    /// Déplace un partage existant vers une autre localisation (déménagement). La location est immuable
    /// côté serveur : on republie le contenu déchiffré à la nouvelle adresse, puis on supprime l'ancien
    /// partage — dans cet ordre, pour ne jamais perdre la scène si la republication échoue.
    /// </summary>
    public Task RepublishAtAsync(Guid shareId, LocationInfo newLocation, Guid? placeId = null)
    {
        return RunPublication(async () =>
        {
            if (RefuseInSession(shareId)) return;
            HousingNpcScenario? scene = null;
            await RunOperation(async () =>
            {
                if (FindOwnShare(shareId) != null) scene = await DownloadAndDecryptSceneAsync(shareId).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (scene == null || await IsCreationRefusedAsync(newLocation).ConfigureAwait(false) || await PrepareNpcsAsync(newLocation, scene).ConfigureAwait(false) is not { } npcs) return; // LastError déjà posé

            await RunOperation(() => MoveShareAsync(shareId, scene, npcs, newLocation, placeId)).ConfigureAwait(false);
        });
    }

    private HousingScenarioEntryDto? FindOwnShare(Guid shareId)
    {
        var share = _ownShares.FirstOrDefault(s => s.Id == shareId);
        if (share == null) LastError = Localization.Loc.Get("HousingScenario.Error.Unavailable");
        return share;
    }

    private async Task MoveShareAsync(Guid shareId, HousingNpcScenario scene, LightNpcs npcs, LocationInfo newLocation, Guid? placeId)
    {
        if (!await InternalRefreshAsync().ConfigureAwait(false))
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.NoAnswer");
            return;
        }
        if (FindOwnShare(shareId) is not { } source) return;

        var movedShareId = Guid.NewGuid();
        await PublishInternalAsync(newLocation, scene, npcs, source.Description,
            new List<string>(source.AllowedIndividuals), new List<string>(source.AllowedSyncshells),
            new List<string>(source.AllowedEditors), movedShareId, placeId: placeId ?? source.PlaceId).ConfigureAwait(false);

        // La republication a échoué (payload vide, upload en erreur) : on garde l'ancien partage.
        if (LastError != null) return;
        ShareAuthors.Remember(_configService, movedShareId, AuthorOf(shareId));

        bool deleted = await _apiController.HousingScenarioDelete(shareId).ConfigureAwait(false);
        if (!deleted)
        {
            _logger.LogWarning("Ancien partage {ShareId} non supprimé après republication", shareId);
            LastError = Localization.Loc.Get("HousingScenario.Error.OldShareNotDeleted");
            return;
        }

        ShareAuthors.Forget(_configService, [shareId]);
        _ownShares = _ownShares.Where(s => s.Id != shareId).ToList();
        if (_ownShares.FirstOrDefault(s => s.Id == movedShareId) is { } moved) _npcService.RelinkMovedScene(scene, moved, source);
        _npcService.UnlinkShare(shareId);
        LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Republished"), source.Description);
        _mediator.Publish(new HousingScenarioSyncPreferenceChangedMessage());
        _logger.LogInformation("Partage {ShareId} republié sur S{Server}:W{Ward}:H{House}",
            shareId, newLocation.ServerId, newLocation.WardId, newLocation.HouseId);
    }

    public Task PrepareForLocationAsync(LocationInfo location, CancellationToken token)
    {
        location = LocalSharePolicy.PublishAddress(location) ?? location;
        if (!_apiController.IsConnected || _configService.Current.DefaultDisableHousingScenarios) return Task.CompletedTask;

        return RunOperation(async () =>
        {
            var shares = await _apiController.HousingScenarioGetForLocation(location).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (shares == null) return;
            _preparedShares = new PreparedShares(location, shares, DateTime.UtcNow);

            var share = SelectShareToApply(SharesOfOthersAt(shares, location), location) ?? FindOwnToShowAt(shares, location);
            if (share == null || IsAlreadyApplied(share)) return;

            var load = _loadTracker.Begin(HousingLoadPhase.Fetching, outdoor: OutdoorAreas.IsOutdoor(location));
            try
            {
                var loaded = await LoadSceneAsync(share, load, token).ConfigureAwait(false);
                if (loaded == null) return;

                token.ThrowIfCancellationRequested();
                load.Enter(HousingLoadPhase.Placing, loaded.Scene.Entries.Count);
                ReplacePendingLoad(load);
                token.Register(load.Dispose);
                load = null;
            }
            finally
            {
                load?.Dispose();
            }
        }, token, keepSuccess: true);
    }

    private void ReplacePendingLoad(HousingLoadTracker.Operation? load)
        => Interlocked.Exchange(ref _pendingLoad, load)?.Dispose();

    private List<HousingScenarioEntryDto>? TakePreparedShares(LocationInfo location)
    {
        var prepared = Interlocked.Exchange(ref _preparedShares, null);
        return prepared != null && LocationMatches(prepared.Location, location)
            && DateTime.UtcNow - prepared.FetchedUtc < PreparedSharesLifetime
            ? prepared.Shares
            : null;
    }

    private List<HousingScenarioEntryDto> SharesOfOthersAt(List<HousingScenarioEntryDto> shares, LocationInfo location)
        => shares.FindAll(s => LocationMatches(s.Location, location) && !s.IsOwner && !IsDisabledForOwner(s.OwnerUid));

    private bool IsDisabledForOwner(string? ownerUid)
        => !string.IsNullOrEmpty(ownerUid) && _configService.Current.PairSyncOverrides.TryGetValue(ownerUid, out var entry) && entry.DisableHousingScenarios == true;

    private static DateTime ModifiedUtcOf(HousingScenarioEntryDto share) => share.UpdatedUtc ?? share.CreatedUtc;

    private HousingScenarioEntryDto? SelectShareToApply(List<HousingScenarioEntryDto> others, LocationInfo location)
    {
        bool outdoor = OutdoorAreas.IsOutdoor(location);
        var selected = LocalSharePolicy.Select(others, _offers.Chosen,
            s => _consent.IsAccepted(s.Id, ModifiedUtcOf(s)) && (!outdoor || _consent.IsReached(s.Id)), s => s.CreatedUtc);
        return selected != null && _npcService.IsCoveredByCopy(selected.Id) ? null : selected;
    }

    public void LeaveLocation()
    {
        _offers.Clear();
        _editableSharesHere = [];
    }

    public async Task ShowAvailableAsync(Guid shareId)
    {
        if (_offers.Choose(shareId) is not { } choice) return;
        _consent.Accept(shareId, ModifiedUtcOf(choice.Share));
        _consent.Reach(shareId);
        foreach (var other in AvailableHere.Where(s => s.Id != shareId)) _consent.Release(other.Id);

        using var showing = _consent.LinkLoad(shareId, choice.Token);
        var token = showing.Token;
        bool isSettled = false;
        await RunOperation(async () =>
        {
            try
            {
                if (_npcService.IsCoveredByCopy(shareId))
                {
                    if (IsApplied && !_ownShares.Any(s => s.Id == AppliedShareId)) await RemoveAppliedInternalAsync().ConfigureAwait(false);
                }
                else if (AvailableHere.Any(s => s.Id == shareId)) await ReplaceAppliedAsync(choice.Share, choice.Location, token).ConfigureAwait(false);
                isSettled = true;
            }
            finally
            {
                if ((!IsApplied || AppliedShareId != shareId) && !_npcService.IsCoveredByCopy(shareId)) _offers.Forget(shareId);
            }
        }, token).ConfigureAwait(false);
        if (!isSettled && !token.IsCancellationRequested) _mediator.Publish(new ShareUnsettledMessage(PlaceElement.Npc));
    }

    public Task HideAsync(Guid shareId)
        => RunOperation(async () =>
        {
            _offers.Forget(shareId);
            if (!IsApplied || AppliedShareId != shareId) return;
            bool uncoversOwn = AppliedLocation is { } location && FindOwnToShowAt(_ownShares, location) != null;
            await RemoveAppliedInternalAsync().ConfigureAwait(false);
            if (uncoversOwn) _mediator.Publish(new HousingScenarioSyncPreferenceChangedMessage());
        });

    public async Task<bool> IsReadableAsync(Guid shareId, CancellationToken token)
        => await ReadSilentlyAsync(async () => AvailableHere.FirstOrDefault(s => s.Id == shareId) is { } share
            ? (await ReadSceneAsync(share, token).ConfigureAwait(false)).Scene : null, token).ConfigureAwait(false) != null;

    public Task<IReadOnlyDictionary<string, long>?> MeasureAsync(Guid shareId, CancellationToken token)
        => ReadSilentlyAsync(async () =>
        {
            if (AvailableHere.FirstOrDefault(s => s.Id == shareId) is not { } share) return null;
            var read = await ReadSceneAsync(share, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (read.Scene == null) return null;
            if (read.Content?.GetFreshFiles(DateTime.UtcNow) != null) return new Dictionary<string, long>(StringComparer.Ordinal);
            return await _sceneFiles.MeasureMissingAsync($"HousingNpcSize_{shareId:N}", NpcSceneFileResolver.CollectFiles(read.Scene.ShownEntries).Values, token).ConfigureAwait(false);
        }, token);

    public Task<IReadOnlyList<Vector3>?> LocateAsync(Guid shareId, CancellationToken token)
        => ReadSilentlyAsync<IReadOnlyList<Vector3>>(async () =>
        {
            if (AvailableHere.FirstOrDefault(s => s.Id == shareId) is not { } share) return null;
            var read = await ReadSceneAsync(share, token).ConfigureAwait(false);
            if (read.Scene != null) return SpotsOf(read.Scene);
            return string.Equals(read.Error, UnavailableError, StringComparison.Ordinal) ? null : [];
        }, token);

    public bool IsCoveredByCopy(Guid shareId) => _npcService.IsCoveredByCopy(shareId);

    public IReadOnlyList<Vector3>? CopySpotsOf(Guid shareId) => _npcService.CopySpotsOf(shareId);

    public Task UncoverAsync(Guid? shareId = null) => _npcService.HideEditingCopiesAsync(shareId);

    public async Task<bool> EditSharedSceneAsync(Guid shareId)
    {
        _npcService.PersistScenes();
        if (_npcService.FindEditingCopyHere(shareId) is not { } existing || (!IsInSession(shareId) && !existing.EditedSincePublish && IsOnlineNewer(existing)))
            await ImportSharedSceneForEditingAsync(shareId, replacesEdits: false).ConfigureAwait(false);
        if (_npcService.FindEditingCopyHere(shareId) is not { } copy) return false;
        _mediator.Publish(new OpenHousingNpcEditorMessage(copy.Id));
        await _npcService.ShowEditingCopyAsync(copy).ConfigureAwait(false);
        if (!copy.Enabled) return false;
        if (AvailableHere.FirstOrDefault(s => s.Id == shareId) is { } offered && IsSwitchedOff(offered)) _switches.TurnOn(SwitchKeysOf(offered), VisitSwitch.Npc);
        await ShowAvailableAsync(shareId).ConfigureAwait(false);
        return copy.Enabled;
    }

    private static IReadOnlyList<string> SwitchKeysOf(HousingScenarioEntryDto share)
        => PlaceKey.From(share.Location) is { } place ? VisitSwitches.KeysOf(place.Area, share.OwnerUid, share.PlaceId, share.Id) : [];

    private bool IsSwitchedOff(HousingScenarioEntryDto share) => _switches.IsOff(SwitchKeysOf(share), VisitSwitch.Npc);

    private async Task UpdateShownCopiesAsync()
    {
        if (_npcService.IsEditorOpen) return;
        _npcService.PersistScenes();
        foreach (var share in _editableSharesHere.Where(s => !IsInSession(s.Id)))
        {
            if (_npcService.FindEditingCopyHere(share.Id) is not { Enabled: true, EditedSincePublish: false } copy || !IsOnlineNewer(copy)) continue;
            if (await DownloadAndDecryptSceneAsync(share.Id).ConfigureAwait(false) is not { } online)
            {
                LastError = null;
                continue;
            }
            if (_npcService.IsEditorOpen || copy.EditedSincePublish) return;
            await _npcService.ReplaceSceneContentAsync(copy.Id, online, share.ContentRevision).ConfigureAwait(false);
        }
    }

    private void AcceptUncovered(List<HousingScenarioEntryDto> others)
    {
        var uncovered = _npcService.TakeUncoveredShares();
        foreach (var share in others.Where(s => uncovered.Contains(s.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture)) && !_consent.IsQuiet(s.Id) && !IsSwitchedOff(s)))
        {
            _consent.Accept(share.Id, ModifiedUtcOf(share));
            _consent.Reach(share.Id);
        }
    }

    public IReadOnlyList<Vector3>? ShownSpotsOf(Guid shareId) => IsApplied && AppliedShareId == shareId ? _appliedSpots : null;

    private static IReadOnlyList<Vector3> SpotsOf(HousingNpcScenario scene) => ArrivalRange.Thin(scene.ShownEntries.SelectMany(StageNpcTransform.Positions));

    private bool IsAlreadyApplied(HousingScenarioEntryDto share)
        => IsApplied && AppliedShareId == share.Id && _appliedRevision == share.ContentRevision;

    private async Task ReplaceAppliedAsync(HousingScenarioEntryDto share, LocationInfo location, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsAlreadyApplied(share))
        {
            _logger.LogDebug("Scénario {ShareId} déjà appliqué, skip", share.Id);
            return;
        }

        if (IsApplied) await RemoveAppliedInternalAsync().ConfigureAwait(false);

        AppliedShareOwnerUid = share.OwnerUid;
        AppliedLocation = location;
        await ApplyAsync(share, location, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Cherche un scénario partagé pour la location courante et l'applique en file-drop dans le dossier ARR.
    /// </summary>
    public async Task<bool> CheckAndApplyForLocationAsync(LocationInfo location, CancellationToken token = default)
    {
        location = LocalSharePolicy.PublishAddress(location) ?? location;
        CancelDelayedCleanup();

        bool isSettled = false;
        await RunOperation(async () =>
        {
            try
            {
                isSettled = await CheckAndApplyInternalAsync(location, token).ConfigureAwait(false);
            }
            finally
            {
                ReplacePendingLoad(null);
                _mediator.Publish(new LocalSharesListedMessage(PlaceElement.Npc));
            }
        }, token, keepSuccess: true).ConfigureAwait(false);
        return isSettled;
    }

    private async Task<bool> CheckAndApplyInternalAsync(LocationInfo location, CancellationToken token)
    {
        if (_configService.Current.DefaultDisableHousingScenarios)
        {
            _logger.LogDebug("Scénarios housing désactivés globalement, apply skip");
            _offers.Clear();
            if (IsApplied)
                await RemoveAppliedInternalAsync().ConfigureAwait(false);
            return true;
        }

        var shares = TakePreparedShares(location)
            ?? await _apiController.HousingScenarioGetForLocation(location).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (shares == null)
        {
            _logger.LogDebug("Scénarios partagés du lieu illisibles, nouvelle lecture à venir");
            _offers.Offer(location, SharesOfOthersAt([.. AvailableHere], location), token);
            if (IsApplied && (IsDisabledForOwner(AppliedShareOwnerUid) || !(AppliedLocation is { } applied && LocationMatches(applied, location))
                    || (IsAppliedOwn && _npcService.OwnTurnedOnAt(location).Count > 0)))
                await RemoveAppliedInternalAsync().ConfigureAwait(false);
            return false;
        }

        shares.RemoveAll(s => !LocationMatches(s.Location, location));

        _editableSharesHere = shares.Where(s => s.CanEdit && !s.IsOwner).ToList();
        var ownToShow = FindOwnToShowAt(shares, location);
        var ownShare = shares.Where(s => s.IsOwner).MaxBy(s => s.CreatedUtc);
        if (ownShare != null && _lastOwnerReminderShareId != ownShare.Id && (ownToShow != null || _npcService.ShowsCopyOf(ownShare.Id)))
        {
            _lastOwnerReminderShareId = ownShare.Id;
            var reminderBody = string.IsNullOrWhiteSpace(ownShare.Description)
                ? Localization.Loc.Get("HousingScenario.Notification.OwnerReminder")
                : string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    Localization.Loc.Get("HousingScenario.Notification.OwnerReminderWithDescription"), ownShare.Description);
            _mediator.Publish(new NotificationMessage(
                Localization.Loc.Get("HousingScenario.Notification.Title"),
                reminderBody,
                MareConfiguration.Models.NotificationType.Info,
                TimeSpan.FromSeconds(6)));
        }

        // 1 seul actif par housing : le plus récent (décision produit)
        var others = SharesOfOthersAt(shares, location);
        _offers.Offer(location, others, token);
        await UpdateShownCopiesAsync().ConfigureAwait(false);
        AcceptUncovered(others);
        var share = SelectShareToApply(others, location);
        if (share == null && IsApplied && others.Exists(s => s.Id == AppliedShareId)) return true;
        share ??= ownToShow;
        if (share == null)
        {
            _logger.LogDebug("Aucun scénario partagé pour cette location");
            if (IsApplied)
            {
                await RemoveAppliedInternalAsync().ConfigureAwait(false);
            }
            return true;
        }

        using var showing = _consent.LinkLoad(share.Id, token);
        await ReplaceAppliedAsync(share, location, showing.Token).ConfigureAwait(false);
        return true;
    }


    private bool IsAppliedOwn => AppliedShareOwnerUid is { Length: > 0 } owner && string.Equals(owner, _apiController.UID, StringComparison.Ordinal);

    private HousingScenarioEntryDto? FindOwnToShowAt(IEnumerable<HousingScenarioEntryDto> shares, LocationInfo location)
        => _npcService.FindOwnToShow(shares.Where(s => s.IsOwner && LocationMatches(s.Location, location)), location);

    public bool CanShowOwnAt(LocationInfo location)
        => IsAppliedOwn || OwnSharesAt(LocalSharePolicy.PublishAddress(location) ?? location).Count > 0;

    public IReadOnlyList<HousingNpcScenario> TurnedOffByRetrieving(HousingScenarioEntryDto share) => _npcService.OwnTurnedOnAt(share.Location);

    public bool IsNoLongerPublished(HousingNpcScenario scene)
        => _hasReadOwnShares && !scene.LinkedShareIsDelegated && PlaceImportPolicy.LinkedShareOf(scene) is { } linked && !_ownShares.Any(s => s.Id == linked);

    public Task ForceApplyOwnShareAsync()
    {
        void Toast(string message, MareConfiguration.Models.NotificationType type)
            => _mediator.Publish(new NotificationMessage("npcsharetest", message, type, TimeSpan.FromSeconds(8)));

        return RunOperation(async () =>
        {
            _logger.LogInformation("npcsharetest : démarrage");

            if (_npcService.CurrentLocation is not { } location)
            {
                LastError = Localization.Loc.Get("HousingNpc.Notif.NoPlace");
                _logger.LogWarning("npcsharetest : aucun lieu connu");
                Toast(LastError, MareConfiguration.Models.NotificationType.Error);
                return;
            }

            var shares = await _apiController.HousingScenarioGetForLocation(location).ConfigureAwait(false);
            if (shares == null)
            {
                _logger.LogWarning("npcsharetest : récupération des partages échouée");
                Toast("Récupération des partages échouée (serveur ?).", MareConfiguration.Models.NotificationType.Error);
                return;
            }

            _logger.LogInformation("npcsharetest : {Count} partage(s) renvoyé(s) par le serveur pour S{Server}:W{Ward}:H{House}:R{Room}",
                shares.Count, location.ServerId, location.WardId, location.HouseId, location.RoomId);

            shares.RemoveAll(s => !LocationMatches(s.Location, location));
            if (shares.Count == 0)
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NoShareHere");
                _logger.LogWarning("npcsharetest : aucun partage pour cette pièce");
                Toast(LastError, MareConfiguration.Models.NotificationType.Error);
                return;
            }

            if (IsApplied) await RemoveAppliedInternalAsync().ConfigureAwait(false);

            var share = shares[0];
            AppliedShareOwnerUid = share.OwnerUid;
            AppliedLocation = location;
            _logger.LogInformation("npcsharetest : application forcée du partage {ShareId} (owner={IsOwner})", share.Id, share.IsOwner);
            await ApplyAsync(share, location, CancellationToken.None).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(LastError))
                Toast(LastError!, MareConfiguration.Models.NotificationType.Error);
            else
                Toast(Localization.Loc.Get("HousingScenario.Success.Applied"), MareConfiguration.Models.NotificationType.Info);
        });
    }

    /// <summary>
    /// Télécharge un partage et en extrait la scène. Renvoie null en posant <see cref="LastError"/>
    /// si le payload est indisponible, illisible, obsolète (v1 ARR) ou vide.
    /// </summary>
    private async Task<HousingNpcScenario?> DownloadAndDecryptSceneAsync(Guid shareId)
    {
        var (sceneJson, error) = await DownloadSceneJsonAsync(shareId).ConfigureAwait(false);
        HousingNpcScenario? scene = null;
        if (sceneJson != null) (scene, error) = ParseScene(sceneJson, shareId);
        if (error != null) LastError = Localization.Loc.Get(error);
        return scene;
    }

    private async Task<(string? Json, string? Error)> DownloadSceneJsonAsync(Guid shareId)
    {
        var payload = await _apiController.HousingScenarioDownload(shareId).ConfigureAwait(false);
        if (payload == null || payload.CipherData == null || payload.Nonce == null || payload.Salt == null || payload.Tag == null) return (null, UnavailableError);

        // Déchiffrement
        byte[] key = ShareCryptoHelper.DeriveKey(payload.ShareId, payload.Salt);
        byte[] plaintext = new byte[payload.CipherData.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(payload.Nonce, payload.CipherData, payload.Tag, plaintext);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            _logger.LogWarning(ex, "Déchiffrement scénario {ShareId} échoué", shareId);
            return (null, "HousingScenario.Error.Decrypt");
        }

        if (plaintext.Length < 2)
        {
            _logger.LogWarning("Payload tronqué pour {ShareId}", shareId);
            return (null, "HousingScenario.Error.Payload");
        }

        // Les partages v1 (file-drop ARR) ne sont plus supportés : UmbraSync spawne ses PNJ
        // nativement et ne dépend plus d'ARealmRepopulated. L'owner doit republier sa scène.
        if (plaintext[0] == PayloadVersionV1)
        {
            _logger.LogInformation("Partage {ShareId} au format ARR (v1) : obsolète, ignoré", shareId);
            return (null, "HousingScenario.Error.LegacyArr");
        }

        if (plaintext[0] != PayloadVersionV2)
        {
            _logger.LogWarning("Version de payload inconnue ({Version}) pour {ShareId}", plaintext[0], shareId);
            return (null, "HousingScenario.Error.Payload");
        }

        try
        {
            return (MessagePackSerializer.Deserialize<HousingScenarioPlaintextV2>(
                new ReadOnlyMemory<byte>(plaintext, 1, plaintext.Length - 1)).SceneJson, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Désérialisation payload scénario échouée {ShareId}", shareId);
            return (null, "HousingScenario.Error.Deserialize");
        }
    }

    private (HousingNpcScenario? Scene, string? Error) ParseScene(string sceneJson, Guid shareId)
    {
        HousingNpcScenario? scene;
        try
        {
            scene = JsonSerializer.Deserialize<HousingNpcScenario>(sceneJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Désérialisation payload scénario échouée {ShareId}", shareId);
            return (null, "HousingScenario.Error.Deserialize");
        }

        scene?.Entries?.RemoveAll(entry => entry == null);
        scene?.LeavePlace();
        if (scene?.Entries == null || scene.Entries.Count == 0)
        {
            _logger.LogWarning("Scène partagée vide pour {ShareId}", shareId);
            return (null, "HousingScenario.Error.EmptyScene");
        }

        int rejectedPaths = scene.Entries.Sum(entry => Utils.GamePathPolicy.Sanitize(entry.LiveData));
        if (rejectedPaths > 0)
            _logger.LogWarning("Scène partagée {ShareId} : {Count} chemin(s) de mod non conforme(s) ignoré(s)", shareId, rejectedPaths);

        return (scene, null);
    }

    private async Task<SceneRead> ReadSceneAsync(HousingScenarioEntryDto share, CancellationToken token)
    {
        var modifiedUtc = ModifiedUtcOf(share);
        var cached = _sceneCache.Find(share.Id, share.ContentRevision, modifiedUtc);
        if (cached == null)
        {
            token.ThrowIfCancellationRequested();
            var (sceneJson, failure) = await DownloadSceneJsonAsync(share.Id).ConfigureAwait(false);
            if (sceneJson == null) return new SceneRead(null, null, failure);
            cached = _sceneCache.Store(share.Id, share.ContentRevision, modifiedUtc, Encoding.UTF8.GetBytes(sceneJson));
            _logger.LogInformation("Scénario {ShareId} récupéré (révision {Revision})", share.Id, share.ContentRevision);
        }
        else
        {
            _logger.LogInformation("Scénario {ShareId} inchangé (révision {Revision}), repris du cache", share.Id, share.ContentRevision);
        }

        var (scene, error) = ParseScene(Encoding.UTF8.GetString(cached.Content), share.Id);
        if (scene == null) _sceneCache.Remove(share.Id);
        return new SceneRead(scene, cached, error);
    }

    private async Task<LoadedScene?> LoadSceneAsync(HousingScenarioEntryDto share, HousingLoadTracker.Operation load, CancellationToken token)
    {
        load.Enter(HousingLoadPhase.Fetching);
        var (scene, cached, error) = await ReadSceneAsync(share, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (scene == null || cached == null)
        {
            LastError = Localization.Loc.Get(error ?? UnavailableError);
            return null;
        }

        if (cached.GetFreshFiles(DateTime.UtcNow) is { } known) return new LoadedScene(scene, known);

        HousingNpcEntry[] entries = [.. scene.ShownEntries];
        var wanted = NpcSceneFileResolver.CollectFiles(entries);
        var files = await _sceneFiles.ResolveOrDownloadAsync($"HousingNpc_{share.Id:N}", entries, load, token).ConfigureAwait(false);
        if (files.Count == wanted.Count) cached.SetFiles(files, DateTime.UtcNow);
        return new LoadedScene(scene, files);
    }

    private async Task ApplyAsync(HousingScenarioEntryDto share, LocationInfo location, CancellationToken token)
    {
        Guid shareId = share.Id;
        using var load = _loadTracker.Begin(HousingLoadPhase.Fetching, outdoor: OutdoorAreas.IsOutdoor(location));
        var loaded = await LoadSceneAsync(share, load, token).ConfigureAwait(false);
        if (loaded == null) return; // LastError déjà posé
        if (_npcService.IsCoveredByCopy(shareId))
        {
            (AppliedShareOwnerUid, AppliedLocation) = (null, null);
            return;
        }
        var scene = loaded.Scene;
        load.Enter(HousingLoadPhase.Placing, scene.Entries.Count);
        ReplacePendingLoad(null);

        // Spawn natif : aucun fichier écrit, aucune dépendance à ARR. Le confinement à la room
        // exacte est garanti par le matching serveur (LocationInfo complet, RoomId inclus).
        bool complete = await _npcService.ApplySharedSceneAsync(shareId, scene, loaded.Files, load, token).ConfigureAwait(false);
        if (!complete || token.IsCancellationRequested)
        {
            await _npcService.RemoveSharedSceneAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _logger.LogInformation("Scène partagée {ShareId} incomplète : PNJ libérés par le jeu pendant la pose", shareId);
            (AppliedShareOwnerUid, AppliedLocation) = (null, null);
            return;
        }

        _appliedSpots = SpotsOf(scene);
        IsApplied = true;
        AppliedShareId = shareId;
        _appliedRevision = share.ContentRevision;
        LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Applied"), share.Description) with { IsDisplay = true };
        _logger.LogInformation("Scène partagée {ShareId} appliquée ({Count} PNJ)", shareId, scene.Entries.Count);
        _mediator.Publish(new HousingScenarioAppliedMessage(shareId, location, share.OwnerUid));
    }

    /// <summary>
    /// Programme la suppression du scénario appliqué dans 15s, annulable si on re-entre dans un housing.
    /// </summary>
    public void ScheduleDelayedCleanup()
    {
        // Sortie du housing : le rappel owner pourra se ré-afficher à la prochaine visite.
        _lastOwnerReminderShareId = null;

        if (!IsApplied) return;

        CancelDelayedCleanup();
        _cleanupDelayCts = new CancellationTokenSource();
        var token = _cleanupDelayCts.Token;

        _logger.LogInformation("Nettoyage du scénario programmé dans 15 secondes");
        _ = Task.Delay(TimeSpan.FromSeconds(15), token).ContinueWith(async t =>
        {
            if (t.IsCanceled) return;
            try
            {
                await RemoveAppliedAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Échec du cleanup différé du scénario");
            }
        }, TaskScheduler.Default);
    }

    private void CancelDelayedCleanup()
    {
        if (_cleanupDelayCts != null)
        {
            _cleanupDelayCts.Cancel();
            _cleanupDelayCts.Dispose();
            _cleanupDelayCts = null;
            _logger.LogDebug("Timer de nettoyage scénario annulé");
        }
    }

    public Task RemoveAppliedAsync()
    {
        return RunOperation(async () =>
        {
            _offers.ForgetChoice();
            if (!IsApplied) return;
            await RemoveAppliedInternalAsync().ConfigureAwait(false);
        });
    }

    private async Task RemoveAppliedInternalAsync()
    {
        await _npcService.RemoveSharedSceneAsync().ConfigureAwait(false);

        IsApplied = false;
        AppliedShareId = null;
        AppliedShareOwnerUid = null;
        AppliedLocation = null;
        _mediator.Publish(new HousingScenarioRemovedMessage());
    }

    /// <summary>
    /// Invalide l'état « appliqué » sans tenter de despawn, quand les acteurs ont déjà disparu par
    /// ailleurs : changement de zone (le jeu les a détruits) ou despawn global côté service PNJ.
    /// </summary>
    /// <remarks>
    /// Sans ça, un retour dans les 15 secondes annulait le nettoyage différé alors que les PNJ
    /// avaient bel et bien disparu : le scénario était vu comme toujours en place et n'était jamais
    /// respawné (« déjà appliqué, skip »).
    /// </remarks>
    public void InvalidateApplied(string reason)
    {
        if (!IsApplied) return;

        _logger.LogInformation("Scénario {ShareId} invalidé ({Reason}), il sera réappliqué à la prochaine occasion", AppliedShareId, reason);
        CancelDelayedCleanup();
        IsApplied = false;
        AppliedShareId = null;
        AppliedShareOwnerUid = null;
        AppliedLocation = null;
        _mediator.Publish(new HousingScenarioRemovedMessage());
    }

    public Task RefreshAsync()
    {
        return RunOperation(async () =>
        {
            await InternalRefreshAsync().ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Refreshed"),
                Localization.Loc.Get("HousingShare.Success.Refreshed.Count", _ownShares.Count));
        });
    }

    public async Task<bool> RefreshSilentlyAsync(bool announceRevoked = true)
    {
        await _operationSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            return await InternalRefreshAsync(announceRevoked).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lecture silencieuse des scénarios partagés en échec");
            return false;
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    private async Task<bool> InternalRefreshAsync(bool announceRevoked = true)
    {
        var shares = await _apiController.HousingScenarioGetOwn().ConfigureAwait(false);
        if (shares != null)
        {
            _ownShares = shares.ToList();
            _hasReadOwnShares = true;
        }

        var scope = _apiController.AccountScope;
        var delegated = await _apiController.HousingScenarioGetDelegatedToMe().ConfigureAwait(false);
        DelegationQuerySupported = delegated != null;
        if (delegated == null || scope.Length == 0 || !string.Equals(scope, _apiController.AccountScope, StringComparison.Ordinal)) return shares != null;
        var delegatedList = delegated.ToList();
        var known = _configService.Current.KnownDelegatedScenarios;
        var fresh = delegatedList.Where(s => known.Add(s.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture))).ToList();
        _delegatedToMe = delegatedList;
        Interlocked.Exchange(ref _delegationsReadAt, Environment.TickCount64);
        _editableSharesHere = _editableSharesHere.Where(s => delegatedList.Exists(d => d.Id == s.Id)).ToList();

        if (fresh.Count > 0)
        {
            _configService.Save();
            foreach (var share in fresh)
                NotifyDelegation(share);
        }

        await PurgeRevokedDelegationsAsync(delegatedList, scope, announceRevoked).ConfigureAwait(false);
        return shares != null;
    }
    
    private async Task PurgeRevokedDelegationsAsync(List<HousingScenarioEntryDto> delegated, string scope, bool announceRevoked)
    {
        var stillGranted = delegated
            .Select(d => d.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture))
            .ToHashSet(StringComparer.Ordinal);

        var revoked = _npcService.RevokedWorkingCopies(stillGranted, scope);
        if (revoked.Count == 0) return;

        var known = _configService.Current.KnownDelegatedScenarios;
        bool knownChanged = false;

        foreach (var scene in revoked)
        {
            _logger.LogInformation("Délégation retirée sur le partage {ShareId}, la copie de travail locale est conservée et déliée", scene.LinkedShareId);
            knownChanged |= known.Remove(scene.LinkedShareId);
            if (PlaceImportPolicy.LinkedShareOf(scene) is { } revokedId) EndSessionOf(revokedId);

            if (IsApplied && AppliedShareId is { } applied
                && string.Equals(applied.ToString("N", System.Globalization.CultureInfo.InvariantCulture),
                    scene.LinkedShareId, StringComparison.Ordinal))
            {
                await RemoveAppliedInternalAsync().ConfigureAwait(false);
            }

            await _npcService.UnlinkCopyAsync(scene).ConfigureAwait(false);
            if (announceRevoked) NotifyRevoked(scene.Title);
        }

        if (knownChanged) _configService.Save();
    }

    private void NotifyRevoked(string title)
    {
        var what = string.IsNullOrWhiteSpace(title)
            ? Localization.Loc.Get("HousingScenario.Delegated.Untitled")
            : title;

        _mediator.Publish(new NotificationMessage(
            Localization.Loc.Get("HousingScenario.Delegated.RevokedTitle"),
            string.Format(System.Globalization.CultureInfo.CurrentCulture,
                Localization.Loc.Get("HousingScenario.Delegated.RevokedBody"), what),
            MareConfiguration.Models.NotificationType.Warning, TimeSpan.FromSeconds(10)));
    }

    private void NotifyDelegation(HousingScenarioEntryDto share)
    {
        var owner = string.IsNullOrWhiteSpace(share.OwnerAlias) ? share.OwnerUid : share.OwnerAlias;
        var what = string.IsNullOrWhiteSpace(share.Description)
            ? Localization.Loc.Get("HousingScenario.Delegated.Untitled")
            : share.Description;

        _mediator.Publish(new NotificationMessage(
            Localization.Loc.Get("HousingScenario.Delegated.NotifTitle"),
            string.Format(System.Globalization.CultureInfo.CurrentCulture,
                Localization.Loc.Get("HousingScenario.Delegated.NotifBody"), owner, what),
            MareConfiguration.Models.NotificationType.Info, TimeSpan.FromSeconds(10)));
    }

    public Task RemoveEditorAsync(Guid shareId, string editorUid)
    {
        return RunOperation(async () =>
        {
            if (!await InternalRefreshAsync().ConfigureAwait(false))
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NoAnswer");
                return;
            }
            if (FindOwnShare(shareId) is not { } share) return;

            var dto = new HousingScenarioUpdateRequestDto
            {
                ShareId = shareId,
                Description = share.Description,
                AllowedIndividuals = [.. share.AllowedIndividuals],
                AllowedSyncshells = [.. share.AllowedSyncshells],
                AllowedEditors = [.. share.AllowedEditors.Where(e => !string.Equals(e, editorUid, StringComparison.OrdinalIgnoreCase))],
            };

            var updated = await _apiController.HousingScenarioUpdate(dto).ConfigureAwait(false);
            if (updated == null)
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.UpdateRefused");
                return;
            }

            _ownShares = _ownShares.Select(s => s.Id == shareId ? updated : s).ToList();
            LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Updated"), updated.Description);
        });
    }
    
    public IReadOnlyList<HousingScenarioEntryDto> GetEditableSharesHere()
    {
        var here = _editableSharesHere;
        var delegated = _delegatedToMe;
        if (delegated.Count == 0 || _npcService.CurrentLocation is not { } location) return here;
        return here.Concat(delegated.Where(d => LocationMatches(d.Location, location) && !here.Any(s => s.Id == d.Id))).ToList();
    }

    private HousingScenarioEntryDto? FindEditable(Guid shareId)
        => _delegatedToMe.Concat(_editableSharesHere).Where(s => s.Id == shareId).MaxBy(s => s.ContentRevision);

    public bool IsOnlineNewer(HousingNpcScenario scene)
        => scene.LinkedShareRevision is { } known && Guid.TryParseExact(scene.LinkedShareId, "N", out var shareId)
            && (scene.LinkedShareIsDelegated ? FindEditable(shareId) : _ownShares.FirstOrDefault(s => s.Id == shareId))?.ContentRevision > known;

    public Task ImportSharedSceneForEditingAsync(Guid shareId, bool replacesEdits = true)
    {
        return RunOperation(async () =>
        {
            if (RefuseInSession(shareId)) return;
            await InternalRefreshAsync().ConfigureAwait(false);
            var entry = FindEditable(shareId);
            if (entry == null)
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.Unavailable");
                return;
            }

            var scene = await DownloadAndDecryptSceneAsync(shareId).ConfigureAwait(false);
            if (scene == null) return; // LastError déjà posé

            if (_npcService.FindEditingCopyHere(shareId) is { } copy)
            {
                _npcService.PersistScenes();
                if (!replacesEdits && copy.EditedSincePublish) return;
                await _npcService.ReplaceSceneContentAsync(copy.Id, scene, entry.ContentRevision).ConfigureAwait(false);
                LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Retrieved"), entry.Description);
                return;
            }

            scene.LinkedShareScope = _apiController.AccountScope;
            var adopted = _npcService.AdoptSharedSceneForEditing(scene, shareId, entry.Description, entry.ContentRevision);
            if (adopted == null)
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NotInHousing");
                return;
            }

            LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.ImportedForEditing"), Localization.Loc.Get("HousingScenario.Success.ImportedForEditing.Detail"));
            _logger.LogInformation("Scénario {ShareId} récupéré pour édition déléguée", shareId);
        });
    }
    
    public async Task<string?> RetrieveOwnCopyAsync(Guid shareId, bool isHidden)
    {
        string? sceneId = null;
        await RunOperation(async () =>
        {
            if (RefuseInSession(shareId)) return;
            if (!await InternalRefreshAsync().ConfigureAwait(false))
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NoAnswer");
                return;
            }
            if (FindOwnShare(shareId) is not { } share || await DownloadAndDecryptSceneAsync(shareId).ConfigureAwait(false) is not { } online) return;
            if (_npcService.AdoptOwnScene(online, share, isHidden) is not { } adopted) return;

            sceneId = adopted.Id;
            bool hasBackup = false;
            if (adopted.LinkedShareRevision < share.ContentRevision)
            {
                hasBackup = _npcService.KeepBackup(adopted.Id, online);
                await _npcService.ReplaceSceneContentAsync(adopted.Id, online, share.ContentRevision).ConfigureAwait(false);
            }
            if (IsApplied && AppliedShareId == shareId) await RemoveAppliedInternalAsync().ConfigureAwait(false);
            if (isHidden) await _npcService.RefreshLocalScenesAsync().ConfigureAwait(false);
            else await _npcService.ShowOnlyAsync(adopted.Id).ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.ImportedForEditing"),
                Localization.Loc.Get(hasBackup ? "HousingScenario.Success.Retrieved.Backup" : "HousingScenario.Success.ImportedForEditing.Detail"));
            _logger.LogInformation("Scénario {ShareId} récupéré sur ce poste ({Count} PNJ)", shareId, adopted.Entries.Count);
        }).ConfigureAwait(false);
        return sceneId;
    }

    public Task RetrieveOwnSceneAsync(string sceneId)
    {
        return RunOperation(async () =>
        {
            if (RefuseInSession(_npcService.LinkedShareOf(sceneId))) return;
            if (!await InternalRefreshAsync().ConfigureAwait(false))
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NoAnswer");
                return;
            }
            if (_npcService.LinkedShareOf(sceneId) is not { } shareId || FindOwnShare(shareId) is not { } share)
            {
                LastError ??= Localization.Loc.Get("HousingScenario.Error.NotLinked");
                return;
            }
            if (await DownloadAndDecryptSceneAsync(shareId).ConfigureAwait(false) is not { } online) return;

            bool hasBackup = _npcService.KeepBackup(sceneId, online);
            if (!await _npcService.ReplaceSceneContentAsync(sceneId, online, share.ContentRevision).ConfigureAwait(false))
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NotLinked");
                return;
            }
            LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Retrieved"), hasBackup ? Localization.Loc.Get("HousingScenario.Success.Retrieved.Backup") : share.Description);
        });
    }

    public Task RepublishEditedSceneAsync(HousingNpcScenario scene, bool overwriteRemote = false, Guid? placeId = null)
    {
        return RunPublication(async () =>
        {
            if (RefuseInSession(PlaceImportPolicy.LinkedShareOf(scene))) return;
            EditedShare? target = null;
            await RunOperation(async () =>
            {
                if (!scene.LinkedShareIsDelegated && !await InternalRefreshAsync().ConfigureAwait(false))
                {
                    LastError = Localization.Loc.Get("HousingScenario.Error.NoAnswer");
                    return;
                }
                target = await FindEditedShareAsync(scene).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (target == null || await PrepareNpcsAsync(target.Location, scene, target.Published).ConfigureAwait(false) is not { } npcs) return;

            await RunOperation(async () =>
            {
                if (await FindEditedShareAsync(scene).ConfigureAwait(false) is not { } share) return;
                await PublishInternalAsync(share.Location, scene, npcs, share.Description,
                    share.Individuals, share.Syncshells, share.Editors, share.Id,
                    overwriteRemote ? null : scene.LinkedShareRevision, scene, placeId, share.Published).ConfigureAwait(false);
            }).ConfigureAwait(false);
        });
    }

    private async Task<EditedShare?> FindEditedShareAsync(HousingNpcScenario scene)
    {
        if (!Guid.TryParseExact(scene.LinkedShareId, "N", out var shareId))
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.NotLinked");
            return null;
        }

        var entry = FindEditable(shareId);
        var owned = _ownShares.FirstOrDefault(s => s.Id == shareId);
        if (owned == null && entry == null)
        {
            await InternalRefreshAsync().ConfigureAwait(false);
            owned = _ownShares.FirstOrDefault(s => s.Id == shareId);
            entry = FindEditable(shareId);
        }
        if (owned == null && entry == null)
        {
            LastError = Localization.Loc.Get(scene.LinkedShareIsDelegated ? "HousingScenario.Error.Forbidden" : "HousingScenario.Error.NoLongerPublished");
            return null;
        }

        var location = entry?.Location ?? new LocationInfo
        {
            ServerId = scene.ServerId,
            TerritoryId = scene.TerritoryId,
            WardId = scene.WardId,
            HouseId = scene.HouseId,
            DivisionId = scene.DivisionId,
            RoomId = scene.RoomId,
        };
        if (owned != null && IsPublishedElsewhere(scene, location)) return null;

        // Le serveur remplace les autorisations à chaque publication du propriétaire. Les
        // réémettre telles qu'il les connaît : republier depuis l'éditeur retirait sinon tous
        // les invités et tous les éditeurs délégués du partage, silencieusement.
        var description = entry?.Description ?? owned?.Description ?? string.Empty;
        var individuals = owned?.AllowedIndividuals.ToList() ?? new List<string>();
        var syncshells = owned?.AllowedSyncshells.ToList() ?? new List<string>();
        var editors = owned?.AllowedEditors.ToList();

        IReadOnlyList<Vector3>? published = null;
        if (scene.LinkedShareIsDelegated && entry != null && OutdoorAreas.IsResidential(location))
        {
            var online = await ReadSceneAsync(entry, CancellationToken.None).ConfigureAwait(false);
            if (online.Scene == null)
            {
                LastError = Localization.Loc.Get(online.Error ?? UnavailableError);
                return null;
            }
            published = [.. online.Scene.Entries.SelectMany(StageNpcTransform.Route)];
        }

        return new EditedShare(shareId, location, description, individuals, syncshells, editors, published);
    }

    public async Task DeleteAsync(Guid shareId)
    {
        if (IsInSession(shareId))
        {
            EndSessionOf(shareId);
            await RunPublication(() => Task.CompletedTask).ConfigureAwait(false);
        }
        await RunOperation(async () =>
        {
            var deletedShare = _ownShares.FirstOrDefault(s => s.Id == shareId);
            bool ok = await _apiController.HousingScenarioDelete(shareId).ConfigureAwait(false);
            if (!ok)
            {
                if (await InternalRefreshAsync().ConfigureAwait(false) && !_ownShares.Any(s => s.Id == shareId)) LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Refreshed"));
                else LastError = Localization.Loc.Get("HousingScenario.Error.DeleteRefused");
                return;
            }
            EndSessionOf(shareId);
            _sceneCache.Remove(shareId);
            ShareAuthors.Forget(_configService, [shareId]);
            if (IsApplied && AppliedShareId == shareId) await RemoveAppliedInternalAsync().ConfigureAwait(false);
            _ownShares = _ownShares.Where(s => s.Id != shareId).ToList();
            _npcService.UnlinkShare(shareId);
            LastSuccess = HubSuccess.For(Localization.Loc.Get("HousingScenario.Success.Deleted"), deletedShare?.Description);
            if (deletedShare != null && _npcService.CurrentLocation is { } here && LocationMatches(deletedShare.Location, LocalSharePolicy.PublishAddress(here) ?? here))
                _mediator.Publish(new HousingScenarioSyncPreferenceChangedMessage());
        }).ConfigureAwait(false);
    }

    private async Task<T?> ReadSilentlyAsync<T>(Func<Task<T?>> read, CancellationToken token) where T : class
    {
        await _operationSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return _disposed ? null : await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Lecture silencieuse d'un scénario partagé en échec");
            return null;
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    private async Task RunOperation(Func<Task> action, CancellationToken token = default, bool keepSuccess = false)
    {
        try
        {
            await _operationSemaphore.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            LastError = null;
            if (!keepSuccess || LastSuccess is { IsDisplay: true }) LastSuccess = null;
            ConflictShareId = null;
            _currentTask = action();
            await _currentTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            _logger.LogDebug("Opération scénario interrompue par l'arrêt du plugin");
        }
        catch (OperationCanceledException) when (token.CanBeCanceled)
        {
            _logger.LogInformation("Chargement du scénario interrompu : lieu quitté ou affichage coupé");
            if (!IsApplied) (AppliedShareOwnerUid, AppliedLocation) = (null, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opération scénario en erreur");
            LastError = Localization.Loc.Get("HousingScenario.Error.Unexpected");
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    private async Task RunPublication(Func<Task> publish, string? acceptedProblem = null)
    {
        Interlocked.Increment(ref _publishing);
        await _publishSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            LastError = null;
            LastSuccess = null;
            ConflictShareId = null;
            _publication = publish;
            _acceptedProblem = acceptedProblem;
            await publish().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            _logger.LogDebug("Publication de scénario interrompue par l'arrêt du plugin");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Publication de scénario en erreur");
            LastError = Localization.Loc.Get("HousingScenario.Error.Unexpected");
        }
        finally
        {
            _publication = null;
            _acceptedProblem = null;
            ReportProgress(null, 0f);
            _publishSemaphore.Release();
            Interlocked.Decrement(ref _publishing);
        }
    }

    private void ReportProgress(string? status, float percent)
    {
        ProgressStatus = status;
        ProgressPercent = percent;
    }
    


    // Égalité stricte de localisation housing
    private static bool LocationMatches(LocationInfo a, LocationInfo b)
    {
        return a.ServerId == b.ServerId
            && a.TerritoryId == b.TerritoryId
            && a.DivisionId == b.DivisionId
            && a.WardId == b.WardId
            && a.HouseId == b.HouseId
            && a.RoomId == b.RoomId;
    }






    private static void Seal(HousingScenarioUploadRequestDto request, string sceneJson)
    {
        byte[] content = MessagePackSerializer.Serialize(new HousingScenarioPlaintextV2 { SceneJson = sceneJson, SceneFormatVersion = 1 });
        byte[] plaintext = [PayloadVersionV2, .. content];
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        using (var aes = new AesGcm(ShareCryptoHelper.DeriveKey(request.ShareId, salt), 16)) aes.Encrypt(nonce, plaintext, cipher, tag);
        (request.CipherData, request.Nonce, request.Salt, request.Tag) = (cipher, nonce, salt, tag);
    }

    /// <summary>
    /// Sérialise la scène pour le partage, en retirant les données « live » (mods) de chaque PNJ :
    /// le visiteur ne possède pas les fichiers de mods, seule l'apparence brute est transmissible.
    /// Les champs de localisation ne sont pas recopiés : le partage est adressé par la
    /// <see cref="LocationInfo"/> du DTO d'upload, et une scène republiée ailleurs (déménagement)
    /// embarquerait sinon une adresse d'origine trompeuse.
    /// </summary>
    private static string SerializeSceneForShare(HousingNpcScenario scene, LightNpcs npcs)
        => SerializeScene(scene.Id, scene.Title, npcs.Entries, npcs.LightTextures);

    private static string SerializeScene(string id, string title, IReadOnlyList<HousingNpcEntry> entries, List<string>? lightTextures)
    {
        var copy = new HousingNpcScenario
        {
            Id = id,
            Title = title,
            Enabled = true,
            LightTextures = lightTextures,
        };

        foreach (var entry in entries)
        {
            copy.Entries.Add(new HousingNpcEntry
            {
                Id = entry.Id,
                DisplayName = entry.DisplayName,
                Appearance = entry.Appearance,
                LiveData = entry.LiveData, // mods inclus : les fichiers sont uploadés par hash au publish
                X = entry.X,
                Y = entry.Y,
                Z = entry.Z,
                Rotation = entry.Rotation,
                FacePlayer = entry.FacePlayer,
                IsOff = entry.IsOff,
                PoseKey = entry.PoseKey,
                Actions = entry.Actions,
                Looping = entry.Looping,
                LoopDelay = entry.LoopDelay,
            });
        }

        return JsonSerializer.Serialize(copy);
    }


    private static HashSet<string> CollectModHashes(IEnumerable<HousingNpcEntry> entries)
    {
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.LiveData == null) continue;
            foreach (var replacements in entry.LiveData.FileReplacements.Values)
            {
                foreach (var rep in replacements)
                {
                    // Les file swaps pointent vers un chemin de jeu, il n'y a rien à transférer.
                    if (!string.IsNullOrEmpty(rep.FileSwapPath) || string.IsNullOrEmpty(rep.Hash)) continue;
                    hashes.Add(rep.Hash);
                }
            }
        }
        return hashes;
    }

    public void Dispose()
    {
        _disposed = true;
        _sessionLifetime.Cancel();
        _session = null;
        _mediator.UnsubscribeAll(this);
        CancelDelayedCleanup();
    }
}
