using MessagePack;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.MareConfiguration;
using UmbraSync.PlayerData.Factories;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.WebAPI.Files;
using UmbraSync.WebAPI.Files.Models;

namespace UmbraSync.Modules.Housing.Services;

/// <summary>
/// Manager du partage de scénarios NPC custom via housing share.
/// </summary>
public sealed class HousingScenarioManager : IDisposable, IMediatorSubscriber
{
    private const byte PayloadVersionV1 = 0x01;
    private const byte PayloadVersionV2 = 0x02;

    private readonly ILogger<HousingScenarioManager> _logger;
    private readonly ApiController _apiController;
    private readonly MareMediator _mediator;
    private readonly HousingNpcScenarioService _npcService;
    private readonly UmbraConfigService _configService;
    private readonly FileUploadManager _fileUploadManager;
    private readonly FileDownloadManagerFactory _fileDownloadManagerFactory;
    private FileDownloadManager? _fileDownloadManager;
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private volatile IReadOnlyList<HousingScenarioEntryDto> _ownShares = Array.Empty<HousingScenarioEntryDto>();
    private volatile IReadOnlyList<HousingScenarioEntryDto> _editableSharesHere = Array.Empty<HousingScenarioEntryDto>();
    private volatile IReadOnlyList<HousingScenarioEntryDto> _delegatedToMe = Array.Empty<HousingScenarioEntryDto>();
    private Task? _currentTask;
    private CancellationTokenSource? _cleanupDelayCts;
    private Guid? _lastOwnerReminderShareId;
    private static readonly TimeSpan PreparedSharesLifetime = TimeSpan.FromSeconds(30);
    private readonly HousingLoadTracker _loadTracker;
    private readonly NpcSceneFileResolver _sceneFiles;
    private readonly HousingContentCache _sceneCache;
    private PreparedShares? _preparedShares;
    private HousingLoadTracker.Operation? _pendingLoad;

    private sealed record PreparedShares(LocationInfo Location, List<HousingScenarioEntryDto> Shares, DateTime FetchedUtc);
    private sealed record LoadedScene(HousingNpcScenario Scene, IReadOnlyDictionary<string, string> Files);

    public HousingScenarioManager(
        ILogger<HousingScenarioManager> logger,
        ApiController apiController,
        MareMediator mediator,
        HousingNpcScenarioService npcService,
        UmbraConfigService configService,
        FileUploadManager fileUploadManager,
        FileDownloadManagerFactory fileDownloadManagerFactory,
        HousingLoadTracker loadTracker,
        NpcSceneFileResolver sceneFiles,
        HousingContentStore contentStore)
    {
        _logger = logger;
        _apiController = apiController;
        _mediator = mediator;
        _npcService = npcService;
        _configService = configService;
        _fileUploadManager = fileUploadManager;
        _fileDownloadManagerFactory = fileDownloadManagerFactory;
        _loadTracker = loadTracker;
        _sceneFiles = sceneFiles;
        _sceneCache = new HousingContentCache(contentStore, "npc");

        _mediator.Subscribe<ConnectedMessage>(this, msg => { _ = RefreshDelegationsOnConnectAsync(); });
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

    public IReadOnlyList<HousingScenarioEntryDto> OwnShares => _ownShares;
    public IReadOnlyList<HousingScenarioEntryDto> DelegatedToMe => _delegatedToMe;
    public bool DelegationQuerySupported { get; private set; }
    public bool IsBusy => _currentTask is { IsCompleted: false };
    public string? LastError { get; private set; }
    public Guid? ConflictShareId { get; private set; }
    public string? LastSuccess { get; private set; }
    public bool IsApplied { get; private set; }
    public Guid? AppliedShareId { get; private set; }
    public string? AppliedShareOwnerUid { get; private set; }
    public Task PublishAsync(LocationInfo location, HousingNpcScenario scene, string description,
        List<string> allowedIndividuals, List<string> allowedSyncshells, List<string>? allowedEditors = null,
        bool overwriteRemote = false)
    {
        return RunOperation(async () =>
        {
            Guid? existingShareId = null;
            int? baseRevision = null;

            if (Guid.TryParseExact(scene.LinkedShareId, "N", out var linked)
                && (_ownShares.Any(s => s.Id == linked) || _editableSharesHere.Any(s => s.Id == linked)))
            {
                existingShareId = linked;
                // Sans révision de référence, le serveur ne vérifie rien : c'est l'écrasement assumé.
                baseRevision = overwriteRemote ? null : scene.LinkedShareRevision;
            }

            await PublishInternalAsync(location, scene, description, allowedIndividuals, allowedSyncshells,
                allowedEditors, existingShareId, baseRevision, scene).ConfigureAwait(false);
        });
    }

    private async Task PublishInternalAsync(LocationInfo location, HousingNpcScenario scene, string description,
        List<string> allowedIndividuals, List<string> allowedSyncshells, List<string>? allowedEditors = null,
        Guid? existingShareId = null, int? baseContentRevision = null, HousingNpcScenario? workingCopy = null,
        bool allowRevisionRecovery = true)
    {
        if (scene.Entries.Count == 0)
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.EmptyScene");
            _logger.LogWarning("Publish refusé : scène vide");
            return;
        }


        var modHashes = CollectModHashes(scene);
        if (modHashes.Count > 0)
        {
            _logger.LogInformation("Publication : upload de {Count} fichier(s) de mod PNJ", modHashes.Count);
            var uploadProgress = new Progress<string>(status => _logger.LogDebug("Upload mods PNJ : {Status}", status));
            var missingLocally = await _fileUploadManager.UploadFiles(modHashes.ToList(), uploadProgress).ConfigureAwait(false);
            int oversizedCount = missingLocally.Count(_fileUploadManager.IsOversizedUpload);
            if (oversizedCount > 0)
            {
                _logger.LogWarning("Publication annulée : {Count} fichier(s) de mod trop volumineux", oversizedCount);
                LastError = Localization.Loc.Get("HousingScenario.Error.OversizedFiles", oversizedCount);
                return;
            }

            if (missingLocally.Count > 0)
                _logger.LogWarning("{Count} fichier(s) de mod introuvable(s) localement à l'upload", missingLocally.Count);
        }

        string sceneJson = SerializeSceneForShare(scene);

        var plaintextDto = new HousingScenarioPlaintextV2
        {
            SceneJson = sceneJson,
            SceneFormatVersion = 1,
        };

        byte[] mapBytes = MessagePackSerializer.Serialize(plaintextDto);
        byte[] dataBytes = new byte[1 + mapBytes.Length];
        dataBytes[0] = PayloadVersionV2;
        Buffer.BlockCopy(mapBytes, 0, dataBytes, 1, mapBytes.Length);

        // Chiffrement AES-GCM. Une republication réutilise l'identifiant du partage : la clé en
        // dérive, et c'est lui qui désigne la scène à mettre à jour côté serveur.
        var shareId = existingShareId ?? Guid.NewGuid();
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] key = ShareCryptoHelper.DeriveKey(shareId, salt);
        byte[] cipher = new byte[dataBytes.Length];
        byte[] tag = new byte[16];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, dataBytes, cipher, tag);
        }

        var uploadDto = new HousingScenarioUploadRequestDto
        {
            ShareId = shareId,
            Location = location,
            Description = description,
            CipherData = cipher,
            Nonce = nonce,
            Salt = salt,
            Tag = tag,
            AllowedIndividuals = allowedIndividuals,
            AllowedSyncshells = allowedSyncshells,
            AllowedEditors = allowedEditors ?? new List<string>(),
            BaseContentRevision = baseContentRevision,
        };

        var result = await _apiController.HousingScenarioUpload(uploadDto).ConfigureAwait(false);

        if (result?.Status == HousingScenarioUploadStatus.Conflict)
        {
            _logger.LogWarning("Republication du scénario {ShareId} refusée : révision locale {Local}, révision serveur {Remote}",
                shareId, baseContentRevision, result.ContentRevision);
            
            await InternalRefreshAsync().ConfigureAwait(false);

            if (allowRevisionRecovery && workingCopy != null && IsSoleEditorOf(shareId))
            {

                _logger.LogInformation("Aucun éditeur tiers sur {ShareId}, recalage sur la révision {Remote} et nouvelle tentative",
                    shareId, result.ContentRevision);

                workingCopy.LinkedShareRevision = result.ContentRevision;
                _npcService.PersistScenes();

                await PublishInternalAsync(location, scene, description, allowedIndividuals, allowedSyncshells,
                    allowedEditors, shareId, result.ContentRevision, workingCopy,
                    allowRevisionRecovery: false).ConfigureAwait(false);
                return;
            }

            LastError = Localization.Loc.Get("HousingScenario.Error.Conflict");
            ConflictShareId = shareId;
            return;
        }

        if (result?.Status == HousingScenarioUploadStatus.Forbidden)
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.Forbidden");
            _logger.LogWarning("Publication du scénario {ShareId} refusée par le serveur", shareId);
            return;
        }
        
        if (workingCopy != null && result != null)
        {

            workingCopy.LinkedShareId = shareId.ToString("N");
            workingCopy.LinkedShareRevision = result.ContentRevision;
            _npcService.PersistScenes();
        }

        await InternalRefreshAsync().ConfigureAwait(false);

        LastSuccess = Localization.Loc.Get("HousingScenario.Success.Published");
        _logger.LogInformation("Scénario {ShareId} publié pour la location S{Server}:W{Ward}:H{House}",
            shareId, location.ServerId, location.WardId, location.HouseId);

        _mediator.Publish(new HousingScenarioPublishedMessage(shareId, location));
    }

    /// <summary>
    /// Déplace un partage existant vers une autre localisation (déménagement). La location est immuable
    /// côté serveur : on republie le contenu déchiffré à la nouvelle adresse, puis on supprime l'ancien
    /// partage — dans cet ordre, pour ne jamais perdre la scène si la republication échoue.
    /// </summary>
    public Task RepublishAtAsync(Guid shareId, LocationInfo newLocation)
    {
        return RunOperation(async () =>
        {
            var source = _ownShares.FirstOrDefault(s => s.Id == shareId);
            if (source == null)
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.Unavailable");
                return;
            }

            var scene = await DownloadAndDecryptSceneAsync(shareId).ConfigureAwait(false);
            if (scene == null) return; // LastError déjà posé

            await PublishInternalAsync(newLocation, scene, source.Description,
                new List<string>(source.AllowedIndividuals), new List<string>(source.AllowedSyncshells),
                new List<string>(source.AllowedEditors)).ConfigureAwait(false);

            // La republication a échoué (payload vide, upload en erreur) : on garde l'ancien partage.
            if (LastError != null) return;

            bool deleted = await _apiController.HousingScenarioDelete(shareId).ConfigureAwait(false);
            if (!deleted)
            {
                _logger.LogWarning("Ancien partage {ShareId} non supprimé après republication", shareId);
                LastError = Localization.Loc.Get("HousingScenario.Error.OldShareNotDeleted");
                return;
            }

            _ownShares = _ownShares.Where(s => s.Id != shareId).ToList();
            LastSuccess = Localization.Loc.Get("HousingScenario.Success.Republished");
            _logger.LogInformation("Partage {ShareId} republié sur S{Server}:W{Ward}:H{House}",
                shareId, newLocation.ServerId, newLocation.WardId, newLocation.HouseId);
        });
    }

    public Task PrepareForLocationAsync(LocationInfo location, CancellationToken token)
    {
        if (!_apiController.IsConnected || _configService.Current.DefaultDisableHousingScenarios) return Task.CompletedTask;

        return RunOperation(async () =>
        {
            var shares = await _apiController.HousingScenarioGetForLocation(location).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _preparedShares = new PreparedShares(location, shares, DateTime.UtcNow);

            var share = SelectShareToApply(shares, location);
            if (share == null || (IsApplied && AppliedShareId == share.Id)) return;

            var load = _loadTracker.Begin(HousingLoadPhase.Fetching);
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
        }, token);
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

    private HousingScenarioEntryDto? SelectShareToApply(List<HousingScenarioEntryDto> shares, LocationInfo location)
    {
        var pairOverrides = _configService.Current.PairSyncOverrides;
        return shares.Find(s => LocationMatches(s.Location, location)
            && !s.IsOwner
            && (string.IsNullOrEmpty(s.OwnerUid)
                || !pairOverrides.TryGetValue(s.OwnerUid, out var ov)
                || ov.DisableHousingScenarios != true));
    }

    /// <summary>
    /// Cherche un scénario partagé pour la location courante et l'applique en file-drop dans le dossier ARR.
    /// </summary>
    public Task CheckAndApplyForLocationAsync(LocationInfo location, CancellationToken token = default)
    {
        CancelDelayedCleanup();

        return RunOperation(async () =>
        {
            try
            {
                await CheckAndApplyInternalAsync(location, token).ConfigureAwait(false);
            }
            finally
            {
                ReplacePendingLoad(null);
            }
        }, token);
    }

    private async Task CheckAndApplyInternalAsync(LocationInfo location, CancellationToken token)
    {
        if (_configService.Current.DefaultDisableHousingScenarios)
        {
            _logger.LogDebug("Scénarios housing désactivés globalement, apply skip");
            if (IsApplied)
                await RemoveAppliedInternalAsync().ConfigureAwait(false);
            return;
        }

        var shares = TakePreparedShares(location)
            ?? await _apiController.HousingScenarioGetForLocation(location).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        shares.RemoveAll(s => !LocationMatches(s.Location, location));

        _editableSharesHere = shares.Where(s => s.CanEdit && !s.IsOwner).ToList();
        var ownShare = shares.Find(s => s.IsOwner);
        if (ownShare != null && _lastOwnerReminderShareId != ownShare.Id)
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
        var share = SelectShareToApply(shares, location);
        if (share == null)
        {
            _logger.LogDebug("Aucun scénario partagé pour cette location");
            if (IsApplied)
            {
                await RemoveAppliedInternalAsync().ConfigureAwait(false);
            }
            return;
        }

        if (IsApplied && AppliedShareId == share.Id)
        {
            _logger.LogDebug("Scénario {ShareId} déjà appliqué, skip", share.Id);
            return;
        }

        // Si un autre scénario est appliqué, on le nettoie d'abord
        if (IsApplied)
        {
            await RemoveAppliedInternalAsync().ConfigureAwait(false);
        }

        AppliedShareOwnerUid = share.OwnerUid;
        await ApplyAsync(share, location, token).ConfigureAwait(false);
    }


    public Task ForceApplyOwnShareAsync()
    {
        void Toast(string message, MareConfiguration.Models.NotificationType type)
            => _mediator.Publish(new NotificationMessage("npcsharetest", message, type, TimeSpan.FromSeconds(8)));

        return RunOperation(async () =>
        {
            _logger.LogInformation("npcsharetest : démarrage");

            if (_npcService.CurrentLocation is not { } location)
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NotInHousing");
                _logger.LogWarning("npcsharetest : hors logement");
                Toast(LastError, MareConfiguration.Models.NotificationType.Error);
                return;
            }

            List<HousingScenarioEntryDto> shares;
            try
            {
                shares = await _apiController.HousingScenarioGetForLocation(location).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "npcsharetest : récupération des partages échouée");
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
        var sceneJson = await DownloadSceneJsonAsync(shareId).ConfigureAwait(false);
        return sceneJson == null ? null : ParseScene(sceneJson, shareId);
    }

    private async Task<string?> DownloadSceneJsonAsync(Guid shareId)
    {
        var payload = await _apiController.HousingScenarioDownload(shareId).ConfigureAwait(false);
        if (payload == null)
        {
            LastError = Localization.Loc.Get("HousingScenario.Error.Unavailable");
            return null;
        }

        // Déchiffrement
        byte[] key = ShareCryptoHelper.DeriveKey(payload.ShareId, payload.Salt);
        byte[] plaintext = new byte[payload.CipherData.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(payload.Nonce, payload.CipherData, payload.Tag, plaintext);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Déchiffrement scénario {ShareId} échoué", shareId);
            LastError = Localization.Loc.Get("HousingScenario.Error.Decrypt");
            return null;
        }

        if (plaintext.Length < 2)
        {
            _logger.LogWarning("Payload tronqué pour {ShareId}", shareId);
            LastError = Localization.Loc.Get("HousingScenario.Error.Payload");
            return null;
        }

        // Les partages v1 (file-drop ARR) ne sont plus supportés : UmbraSync spawne ses PNJ
        // nativement et ne dépend plus d'ARealmRepopulated. L'owner doit republier sa scène.
        if (plaintext[0] == PayloadVersionV1)
        {
            _logger.LogInformation("Partage {ShareId} au format ARR (v1) : obsolète, ignoré", shareId);
            LastError = Localization.Loc.Get("HousingScenario.Error.LegacyArr");
            return null;
        }

        if (plaintext[0] != PayloadVersionV2)
        {
            _logger.LogWarning("Version de payload inconnue ({Version}) pour {ShareId}", plaintext[0], shareId);
            LastError = Localization.Loc.Get("HousingScenario.Error.Payload");
            return null;
        }

        try
        {
            return MessagePackSerializer.Deserialize<HousingScenarioPlaintextV2>(
                new ReadOnlyMemory<byte>(plaintext, 1, plaintext.Length - 1)).SceneJson;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Désérialisation payload scénario échouée {ShareId}", shareId);
            LastError = Localization.Loc.Get("HousingScenario.Error.Deserialize");
            return null;
        }
    }

    private HousingNpcScenario? ParseScene(string sceneJson, Guid shareId)
    {
        HousingNpcScenario? scene;
        try
        {
            scene = JsonSerializer.Deserialize<HousingNpcScenario>(sceneJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Désérialisation payload scénario échouée {ShareId}", shareId);
            LastError = Localization.Loc.Get("HousingScenario.Error.Deserialize");
            return null;
        }

        scene?.Entries?.RemoveAll(entry => entry == null);
        if (scene?.Entries == null || scene.Entries.Count == 0)
        {
            _logger.LogWarning("Scène partagée vide pour {ShareId}", shareId);
            LastError = Localization.Loc.Get("HousingScenario.Error.EmptyScene");
            return null;
        }

        int rejectedPaths = scene.Entries.Sum(entry => Utils.GamePathPolicy.Sanitize(entry.LiveData));
        if (rejectedPaths > 0)
            _logger.LogWarning("Scène partagée {ShareId} : {Count} chemin(s) de mod non conforme(s) ignoré(s)", shareId, rejectedPaths);

        return scene;
    }

    private async Task<LoadedScene?> LoadSceneAsync(HousingScenarioEntryDto share, HousingLoadTracker.Operation load, CancellationToken token)
    {
        load.Enter(HousingLoadPhase.Fetching);
        var modifiedUtc = share.UpdatedUtc ?? share.CreatedUtc;
        var cached = _sceneCache.Find(share.Id, share.ContentRevision, modifiedUtc);
        if (cached == null)
        {
            var sceneJson = await DownloadSceneJsonAsync(share.Id).ConfigureAwait(false);
            if (sceneJson == null) return null;
            token.ThrowIfCancellationRequested();
            cached = _sceneCache.Store(share.Id, share.ContentRevision, modifiedUtc, Encoding.UTF8.GetBytes(sceneJson));
            _logger.LogInformation("Scénario {ShareId} récupéré (révision {Revision})", share.Id, share.ContentRevision);
        }
        else
        {
            _logger.LogInformation("Scénario {ShareId} inchangé (révision {Revision}), repris du cache", share.Id, share.ContentRevision);
        }

        var scene = ParseScene(Encoding.UTF8.GetString(cached.Content), share.Id);
        if (scene == null)
        {
            _sceneCache.Remove(share.Id);
            return null;
        }

        if (cached.GetFreshFiles(DateTime.UtcNow) is { } known) return new LoadedScene(scene, known);

        var wanted = NpcSceneFileResolver.CollectFiles(scene.Entries);
        var files = await _sceneFiles.ResolveAsync(wanted.Keys, load, token).ConfigureAwait(false);
        var missing = wanted.Where(f => !files.ContainsKey(f.Key))
            .Select(f => new FileReplacementData { Hash = f.Key, GamePaths = f.Value.GamePaths })
            .ToList();
        if (missing.Count > 0)
        {
            await DownloadMissingModsAsync(missing, share.Id, load, token).ConfigureAwait(false);
            var downloaded = await _sceneFiles.ResolveAsync(missing.Select(f => f.Hash).ToList(), load, token).ConfigureAwait(false);
            foreach (var (hash, path) in downloaded) files[hash] = path;
        }

        if (files.Count == wanted.Count) cached.SetFiles(files, DateTime.UtcNow);
        return new LoadedScene(scene, files);
    }

    private async Task ApplyAsync(HousingScenarioEntryDto share, LocationInfo location, CancellationToken token)
    {
        Guid shareId = share.Id;
        using var load = _loadTracker.Begin(HousingLoadPhase.Fetching);
        var loaded = await LoadSceneAsync(share, load, token).ConfigureAwait(false);
        if (loaded == null) return; // LastError déjà posé
        var scene = loaded.Scene;
        load.Enter(HousingLoadPhase.Placing, scene.Entries.Count);
        ReplacePendingLoad(null);

        // Spawn natif : aucun fichier écrit, aucune dépendance à ARR. Le confinement à la room
        // exacte est garanti par le matching serveur (LocationInfo complet, RoomId inclus).
        await _npcService.ApplySharedSceneAsync(scene, loaded.Files, load, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        IsApplied = true;
        AppliedShareId = shareId;
        LastSuccess = Localization.Loc.Get("HousingScenario.Success.Applied");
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
        _mediator.Publish(new HousingScenarioRemovedMessage());
    }

    public Task RefreshAsync()
    {
        return RunOperation(InternalRefreshAsync);
    }

    private async Task InternalRefreshAsync()
    {
        var shares = await _apiController.HousingScenarioGetOwn().ConfigureAwait(false);
        _ownShares = shares?.ToList() ?? (IReadOnlyList<HousingScenarioEntryDto>)Array.Empty<HousingScenarioEntryDto>();

        var delegated = await _apiController.HousingScenarioGetDelegatedToMe().ConfigureAwait(false);
        DelegationQuerySupported = delegated != null;
        if (delegated == null) return;
        var delegatedList = delegated.ToList();
        var known = _configService.Current.KnownDelegatedScenarios;
        var fresh = delegatedList.Where(s => known.Add(s.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture))).ToList();
        _delegatedToMe = delegatedList;

        if (fresh.Count > 0)
        {
            _configService.Save();
            foreach (var share in fresh)
                NotifyDelegation(share);
        }

        await PurgeRevokedDelegationsAsync(delegatedList).ConfigureAwait(false);
    }
    
    private async Task PurgeRevokedDelegationsAsync(List<HousingScenarioEntryDto> delegated)
    {
        var stillGranted = delegated
            .Select(d => d.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture))
            .ToHashSet(StringComparer.Ordinal);

        var revoked = _npcService.DelegatedWorkingCopies()
            .Where(s => !stillGranted.Contains(s.LinkedShareId))
            .ToList();
        if (revoked.Count == 0) return;

        var known = _configService.Current.KnownDelegatedScenarios;
        bool knownChanged = false;

        foreach (var scene in revoked)
        {
            _logger.LogInformation("Délégation retirée sur le partage {ShareId}, la copie de travail locale est supprimée", scene.LinkedShareId);
            knownChanged |= known.Remove(scene.LinkedShareId);

            if (IsApplied && AppliedShareId is { } applied
                && string.Equals(applied.ToString("N", System.Globalization.CultureInfo.InvariantCulture),
                    scene.LinkedShareId, StringComparison.Ordinal))
            {
                await RemoveAppliedInternalAsync().ConfigureAwait(false);
            }

            await _npcService.RemoveSceneAsync(scene.Id).ConfigureAwait(false);
            NotifyRevoked(scene.Title);
        }

        if (knownChanged) _configService.Save();
    }

    /// <summary>
    /// Vrai quand l'appelant est le seul à pouvoir publier ce partage : il en est propriétaire et
    /// n'a délégué l'édition à personne. Un conflit de version n'a alors aucun tiers pour cause.
    /// </summary>
    private bool IsSoleEditorOf(Guid shareId)
    {
        var share = _ownShares.FirstOrDefault(s => s.Id == shareId);
        return share is { IsOwner: true } && share.AllowedEditors.Count == 0;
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

    public Task UpdateVisibilityAsync(Guid shareId, string description, List<string> allowedIndividuals,
        List<string> allowedSyncshells, List<string>? allowedEditors = null)
    {
        return RunOperation(async () =>
        {
            var dto = new HousingScenarioUpdateRequestDto
            {
                ShareId = shareId,
                Description = description,
                AllowedIndividuals = allowedIndividuals,
                AllowedSyncshells = allowedSyncshells,
                AllowedEditors = allowedEditors ?? new List<string>(),
            };

            var updated = await _apiController.HousingScenarioUpdate(dto).ConfigureAwait(false);
            if (updated == null)
            {
                LastError = "Mise à jour scénario refusée.";
                return;
            }

            _ownShares = _ownShares.Select(s => s.Id == shareId ? updated : s).ToList();
            LastSuccess = "Scénario mis à jour.";
        });
    }
    
    public IReadOnlyList<HousingScenarioEntryDto> EditableSharesHere => _editableSharesHere;
    public Task ImportSharedSceneForEditingAsync(Guid shareId)
    {
        return RunOperation(async () =>
        {
            var entry = _editableSharesHere.FirstOrDefault(s => s.Id == shareId);
            if (entry == null)
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.Unavailable");
                return;
            }

            var scene = await DownloadAndDecryptSceneAsync(shareId).ConfigureAwait(false);
            if (scene == null) return; // LastError déjà posé

            var adopted = _npcService.AdoptSharedSceneForEditing(scene, shareId, entry.Description, entry.ContentRevision);
            if (adopted == null)
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NotInHousing");
                return;
            }

            LastSuccess = Localization.Loc.Get("HousingScenario.Success.ImportedForEditing");
            _logger.LogInformation("Scénario {ShareId} récupéré pour édition déléguée", shareId);
        });
    }
    
    public Task RepublishEditedSceneAsync(HousingNpcScenario scene, bool overwriteRemote = false)
    {
        return RunOperation(async () =>
        {
            if (!Guid.TryParseExact(scene.LinkedShareId, "N", out var shareId))
            {
                LastError = Localization.Loc.Get("HousingScenario.Error.NotLinked");
                return;
            }

            var entry = _editableSharesHere.FirstOrDefault(s => s.Id == shareId);
            var location = entry?.Location ?? new LocationInfo
            {
                ServerId = scene.ServerId,
                TerritoryId = scene.TerritoryId,
                WardId = scene.WardId,
                HouseId = scene.HouseId,
                DivisionId = scene.DivisionId,
                RoomId = scene.RoomId,
            };

            // Le serveur remplace les autorisations à chaque publication du propriétaire. Les
            // réémettre telles qu'il les connaît : republier depuis l'éditeur retirait sinon tous
            // les invités et tous les éditeurs délégués du partage, silencieusement.
            var owned = _ownShares.FirstOrDefault(s => s.Id == shareId);
            if (owned == null && entry == null)
            {
                await InternalRefreshAsync().ConfigureAwait(false);
                owned = _ownShares.FirstOrDefault(s => s.Id == shareId);
            }

            var description = entry?.Description ?? owned?.Description ?? string.Empty;
            var individuals = owned?.AllowedIndividuals.ToList() ?? new List<string>();
            var syncshells = owned?.AllowedSyncshells.ToList() ?? new List<string>();
            var editors = owned?.AllowedEditors.ToList();

            await PublishInternalAsync(location, scene, description,
                individuals, syncshells, editors, shareId,
                overwriteRemote ? null : scene.LinkedShareRevision, scene).ConfigureAwait(false);
        });
    }

    public Task DeleteAsync(Guid shareId)
    {
        return RunOperation(async () =>
        {
            bool ok = await _apiController.HousingScenarioDelete(shareId).ConfigureAwait(false);
            if (!ok)
            {
                LastError = "Suppression scénario refusée.";
                return;
            }
            _sceneCache.Remove(shareId);
            _ownShares = _ownShares.Where(s => s.Id != shareId).ToList();
            LastSuccess = "Scénario supprimé.";
        });
    }


    private async Task RunOperation(Func<Task> action, CancellationToken token = default)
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
            LastSuccess = null;
            ConflictShareId = null;
            _currentTask = action();
            await _currentTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.CanBeCanceled)
        {
            _logger.LogInformation("Chargement du scénario interrompu : logement quitté");
            if (!IsApplied) AppliedShareOwnerUid = null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opération scénario en erreur");
            LastError = "Erreur inattendue lors de l'opération scénario.";
        }
        finally
        {
            _operationSemaphore.Release();
        }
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






    /// <summary>
    /// Sérialise la scène pour le partage, en retirant les données « live » (mods) de chaque PNJ :
    /// le visiteur ne possède pas les fichiers de mods, seule l'apparence brute est transmissible.
    /// Les champs de localisation ne sont pas recopiés : le partage est adressé par la
    /// <see cref="LocationInfo"/> du DTO d'upload, et une scène republiée ailleurs (déménagement)
    /// embarquerait sinon une adresse d'origine trompeuse.
    /// </summary>
    private static string SerializeSceneForShare(HousingNpcScenario scene)
    {
        var copy = new HousingNpcScenario
        {
            Id = scene.Id,
            Title = scene.Title,
            Enabled = true,
        };

        foreach (var entry in scene.Entries)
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
                PoseKey = entry.PoseKey,
                Actions = entry.Actions,
                Looping = entry.Looping,
                LoopDelay = entry.LoopDelay,
            });
        }

        return JsonSerializer.Serialize(copy);
    }


    private static HashSet<string> CollectModHashes(HousingNpcScenario scene)
    {
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in scene.Entries)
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

    /// <summary>Télécharge les fichiers de mods du partage absents du cache local.</summary>
    private async Task DownloadMissingModsAsync(List<FileReplacementData> missing, Guid shareId,
        HousingLoadTracker.Operation load, CancellationToken token)
    {
        _logger.LogInformation("Scène partagée {ShareId} : téléchargement de {Count} fichier(s) de mod", shareId, missing.Count);
        _fileDownloadManager ??= _fileDownloadManagerFactory.Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromMinutes(10));
        var progress = new FileDownloadStatus { TotalFiles = missing.Count };
        load.EnterDownload(progress);
        var downloadId = $"HousingNpc_{shareId:N}";
        try
        {
            await _fileDownloadManager.InitiateDownloadList(downloadId, missing, cts.Token).ConfigureAwait(false);
            await _fileDownloadManager.DownloadFiles(downloadId, missing, cts.Token, progress).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Téléchargement des mods de la scène partagée {ShareId} échoué", shareId);
        }
        token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        _mediator.UnsubscribeAll(this);
        CancelDelayedCleanup();
        _fileDownloadManager?.Dispose();
    }
}
