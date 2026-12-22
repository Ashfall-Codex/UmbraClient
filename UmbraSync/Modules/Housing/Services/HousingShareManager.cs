using MessagePack;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingShare;
using UmbraSync.FileCache;
using UmbraSync.Interop.Ipc;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.PlayerData.Factories;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.WebAPI.Files;
using UmbraSync.WebAPI.Files.Models;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingShareManager : IDisposable
{
    internal const string HousingModPrefix = "UmbraHousing_";
    private const string StagingModPrefix = "UmbraHousingStaging_";

    private static readonly char[] PathSeparators = ['/', '\\'];

    private const byte PayloadVersionFileTransfer = 1;
    private const int MaxPayloadEntries = 50_000;
    private static readonly MessagePackSerializerOptions UntrustedPayloadOptions =
        MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);

    private readonly ILogger<HousingShareManager> _logger;
    private readonly ApiController _apiController;
    private readonly HousingFurnitureScanner _scanner;
    private readonly IpcCallerPenumbra _penumbra;
    private readonly MareMediator _mediator;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCacheManager _fileCacheManager;
    private readonly FileUploadManager _fileUploadManager;
    private readonly FileDownloadManagerFactory _fileDownloadManagerFactory;
    private readonly UmbraConfigService _configService;
    private readonly HousingFurnitureRedrawService _furnitureRedraw;
    private HousingFurnitureRedrawService.Target _appliedRedrawTarget = HousingFurnitureRedrawService.Target.Empty;
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private readonly List<HousingShareEntryDto> _ownShares = new();
    private FileDownloadManager? _fileDownloadManager;
    private string? _installedModDirName;
    private Task? _currentTask;
    private CancellationTokenSource? _cleanupDelayCts;
    private static readonly TimeSpan PreparedSharesLifetime = TimeSpan.FromSeconds(30);
    private readonly HousingContentCache _contentCache;
    private PreparedShares? _preparedShares;
    private HousingLoadTracker.Operation? _pendingLoad;

    private sealed record ShareContent(IReadOnlyDictionary<string, string> Hashes, IReadOnlyCollection<string> UnavailablePaths);
    private sealed record PreparedShares(LocationInfo Location, List<HousingShareEntryDto> Shares, DateTime FetchedUtc);

    public HousingShareManager(ILogger<HousingShareManager> logger, ApiController apiController,
        HousingFurnitureScanner scanner, IpcCallerPenumbra penumbra, MareMediator mediator,
        DalamudUtilService dalamudUtil,
        FileCacheManager fileCacheManager, FileUploadManager fileUploadManager,
        FileDownloadManagerFactory fileDownloadManagerFactory, UmbraConfigService configService,
        HousingFurnitureRedrawService furnitureRedraw, HousingContentStore contentStore)
    {
        _contentCache = new HousingContentCache(contentStore, "furniture");
        _furnitureRedraw = furnitureRedraw;
        _logger = logger;
        _apiController = apiController;
        _scanner = scanner;
        _penumbra = penumbra;
        _mediator = mediator;
        _dalamudUtil = dalamudUtil;
        _fileCacheManager = fileCacheManager;
        _fileUploadManager = fileUploadManager;
        _fileDownloadManagerFactory = fileDownloadManagerFactory;
        _configService = configService;
    }

    public IReadOnlyList<HousingShareEntryDto> OwnShares => _ownShares;
    public bool IsBusy => _currentTask is { IsCompleted: false };
    public string? LastError { get; private set; }
    public string? LastSuccess { get; private set; }
    public bool IsApplied { get; private set; }
    public Guid? AppliedShareId { get; private set; }
    public string? AppliedShareOwnerUid { get; private set; }
    public HousingLoadTracker Load { get; } = new();
    public string? ProgressStatus { get; private set; }
    public float ProgressPercent { get; private set; }

    private static bool LocationMatches(LocationInfo a, LocationInfo b)
    {
        return a.ServerId == b.ServerId
            && a.TerritoryId == b.TerritoryId
            && a.DivisionId == b.DivisionId
            && a.WardId == b.WardId
            && a.HouseId == b.HouseId
            && a.RoomId == b.RoomId;
    }

    public Task PublishAsync(LocationInfo location, string description, List<string> allowedIndividuals, List<string> allowedSyncshells, bool disableSourceMods = false)
    {
        return RunOperation(async () =>
        {
            if (!_dalamudUtil.IsInHousingMode)
            {
                LastError = Loc.Get("HousingShare.Error.NotInHousingMode");
                return;
            }

            var modPaths = _scanner.GetCollectedPaths();
            if (modPaths.Count == 0)
            {
                LastError = Loc.Get("HousingShare.Error.NoModsDetected");
                return;
            }

            // Hachage des fichiers locaux
            ProgressStatus = Loc.Get("HousingShare.Progress.Hashing");
            ProgressPercent = 0.10f;
            var resolvedPaths = modPaths.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var fileCaches = _fileCacheManager.GetFileCachesByPaths(resolvedPaths);

            // Construire gamePath → hash. Défense en profondeur (issue #98) : on ne publie
            // QUE des paths housing safe. Le scanner filtre déjà à la collecte, mais on rejoue
            // la garde ici au cas où un futur chemin de collecte oublierait ce check.
            var modRoot = _penumbra.GetModDirectoryRaw();
            var hashPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            // Mods sources dont chaque fichier collecté part bien dans le share / dont au moins un est perdu.
            var contributingMods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var incompleteMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unsafePathCount = 0;
            foreach (var (gamePath, resolvedPath) in modPaths)
            {
                var ownerMod = ExtractModDirName(resolvedPath, modRoot);
                bool published = false;

                if (!HousingFurnitureScanner.IsHousingShareSafePath(gamePath))
                {
                    unsafePathCount++;
                    _logger.LogWarning("PublishAsync : rejet d'un gamePath hors whitelist housing : {GamePath}", gamePath);
                }
                else if (fileCaches.TryGetValue(resolvedPath, out var cacheEntity) && cacheEntity != null)
                {
                    hashPaths[gamePath] = cacheEntity.Hash;
                    published = true;
                }
                else
                {
                    _logger.LogWarning("Impossible de hacher le fichier {Path} pour le gamePath {GamePath}, ignoré", resolvedPath, gamePath);
                }

                if (ownerMod == null) continue;
                if (published) contributingMods[gamePath] = ownerMod;
                else incompleteMods.Add(ownerMod);
            }
            if (unsafePathCount > 0)
            {
                _logger.LogWarning("PublishAsync : {Count} path(s) non-housing rejeté(s) avant upload", unsafePathCount);
            }

            // Ne pas publier de meuble à moitié : un .mtrl transmis sans la .tex qu'il référence
            // s'affiche en noir chez tous les visiteurs. Cohérence garantie dès la source.
            var incompletePublished = PruneIncompleteFurniture(
                modPaths.Keys.Where(p => HousingSharePathPolicy.IsHousingPath(p) && HousingSharePathPolicy.HasAllowedExtension(p)),
                hashPaths);
            if (incompletePublished > 0)
            {
                _logger.LogWarning("PublishAsync : {Count} meuble(s) incomplet(s) exclu(s) du partage", incompletePublished);
                // Un meuble exclu signifie que son mod source n'est pas couvert par le share.
                foreach (var (gamePath, ownerMod) in contributingMods)
                {
                    if (!hashPaths.ContainsKey(gamePath)) incompleteMods.Add(ownerMod);
                }
            }

            if (hashPaths.Count == 0)
            {
                LastError = Loc.Get("HousingShare.Error.HashingFailed");
                return;
            }

            var hashList = new HashSet<string>(hashPaths.Values, StringComparer.Ordinal);

            // Upload des fichiers sur le serveur
            ProgressStatus = Loc.Get("HousingShare.Progress.Uploading");
            ProgressPercent = 0.30f;
            var uploadProgress = new Progress<string>(status => ProgressStatus = status);
            var missingLocally = await _fileUploadManager.UploadFiles(hashList.ToList(), uploadProgress).ConfigureAwait(false);
            int oversizedCount = missingLocally.Count(_fileUploadManager.IsOversizedUpload);
            if (oversizedCount > 0)
            {
                _logger.LogWarning("PublishAsync : {Count} fichier(s) trop volumineux, publication annulée", oversizedCount);
                LastError = Loc.Get("HousingShare.Error.OversizedFiles", oversizedCount);
                return;
            }

            if (missingLocally.Count > 0)
            {
                _logger.LogWarning("{Count} fichiers manquants localement lors de l'upload housing", missingLocally.Count);
            }

            // Sérialiser avec préfixe de version v1
            ProgressStatus = Loc.Get("HousingShare.Progress.Applying");
            ProgressPercent = 0.80f;
            var mapBytes = MessagePackSerializer.Serialize(hashPaths);
            var dataBytes = new byte[1 + mapBytes.Length];
            dataBytes[0] = PayloadVersionFileTransfer;
            Buffer.BlockCopy(mapBytes, 0, dataBytes, 1, mapBytes.Length);

            var shareId = Guid.NewGuid();
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] key = ShareCryptoHelper.DeriveKey(shareId, salt);

            byte[] cipher = new byte[dataBytes.Length];
            byte[] tag = new byte[16];

            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(nonce, dataBytes, cipher, tag);
            }

            var uploadDto = new HousingShareUploadRequestDto
            {
                ShareId = shareId,
                Location = location,
                Description = description,
                CipherData = cipher,
                Nonce = nonce,
                Salt = salt,
                Tag = tag,
                AllowedIndividuals = allowedIndividuals,
                AllowedSyncshells = allowedSyncshells
            };

            await _apiController.HousingShareUpload(uploadDto).ConfigureAwait(false);
            await InternalRefreshAsync().ConfigureAwait(false);
            // Compter ce qui part réellement dans le share, pas ce que le scan avait collecté :
            // les meubles incomplets viennent d'en être écartés.
            var furnitureCount = CountDistinctFurniture(hashPaths.Keys);

            // Arrêter le scan après la publication
            _scanner.StopScan();

            LastSuccess = string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingShare.Success.Published"), furnitureCount);
            _logger.LogInformation("Housing share {ShareId} uploaded with {Count} furniture items ({Files} files, {Hashes} unique hashes)",
                shareId, furnitureCount, hashPaths.Count, hashList.Count);

            // Désactivation des mods sources si demandé (le mod reste sur disque mais est désactivé dans Penumbra)
            if (disableSourceMods)
            {
                var sourceMods = _scanner.GetSourceHousingModDirectories();
                if (sourceMods.Count > 0)
                {
                    var defaultCollId = await _penumbra.GetDefaultCollectionIdAsync().ConfigureAwait(false);
                    if (defaultCollId != null && defaultCollId.Value != Guid.Empty)
                    {
                        var disabledMods = new List<string>();
                        var keptMods = new List<string>();
                        foreach (var modDirName in sourceMods)
                        {
                            // Désactiver un mod dont le share ne transporte pas tout le contenu ferait
                            // disparaître ce qui n'a pas été capturé (revêtements, textures partagées…).
                            if (incompleteMods.Contains(modDirName))
                            {
                                keptMods.Add(modDirName);
                                _logger.LogWarning("Mod source housing {ModDir} conservé actif : contenu non couvert par le share", modDirName);
                                continue;
                            }

                            var result = await _penumbra.TrySetModEnabledAsync(_logger, defaultCollId.Value, modDirName, false).ConfigureAwait(false);
                            _logger.LogInformation("Désactivation du mod source housing {ModDir} : {Result}", modDirName, result);
                            disabledMods.Add(modDirName);
                        }
                        if (disabledMods.Count > 0)
                        {
                            LastSuccess += " " + string.Format(CultureInfo.CurrentCulture,
                                Loc.Get("HousingShare.SourceMod.Disabled"), string.Join(", ", disabledMods));
                        }
                        if (keptMods.Count > 0)
                        {
                            LastSuccess += " " + string.Format(CultureInfo.CurrentCulture,
                                Loc.Get("HousingShare.SourceMod.KeptActive"), string.Join(", ", keptMods));
                        }
                    }
                }
            }

            _mediator.Publish(new NotificationMessage(
                Loc.Get("HousingShare.Notification.ShareTitle"),
                string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingShare.Success.Published"), furnitureCount),
                NotificationType.Success,
                TimeSpan.FromSeconds(4)));
        });
    }

    public Task UpdateVisibilityAsync(Guid shareId, string description, List<string> allowedIndividuals, List<string> allowedSyncshells)
    {
        return RunOperation(async () =>
        {
            var dto = new HousingShareUpdateRequestDto
            {
                ShareId = shareId,
                Description = description,
                AllowedIndividuals = allowedIndividuals,
                AllowedSyncshells = allowedSyncshells
            };

            var updated = await _apiController.HousingShareUpdate(dto).ConfigureAwait(false);
            if (updated == null)
            {
                LastError = Loc.Get("HousingShare.Error.UpdateFailed");
                return;
            }

            var idx = _ownShares.FindIndex(s => s.Id == shareId);
            if (idx >= 0) _ownShares[idx] = updated;

            LastSuccess = Loc.Get("HousingShare.Success.Updated");
            _logger.LogInformation("Housing share {ShareId} visibility updated", shareId);
        });
    }

    // Vérifie si un share housing existe pour cette localisation et l'applique le cas échéant.
    // Englobe toute la logique (recherche API + skip + download + apply + nettoyage).
    public Task CheckAndApplyForLocationAsync(LocationInfo location, CancellationToken token = default)
    {
        // Annuler le timer de nettoyage différé si on re-entre dans un housing
        CancelDelayedCleanup();

        return RunOperation(() => Task.Run(async () =>
        {
            CancelDelayedCleanup();
            try
            {
                await CheckAndApplyInternalAsync(location, token).ConfigureAwait(false);
            }
            finally
            {
                ReplacePendingLoad(null);
            }
        }, token), token);
    }

    public Task PrepareForLocationAsync(LocationInfo location, CancellationToken token)
    {
        if (!_apiController.IsConnected || _configService.Current.DefaultDisableHousingMods) return Task.CompletedTask;

        return RunOperation(() => Task.Run(async () =>
        {
            ProgressStatus = Loc.Get("HousingShare.Progress.Searching");
            var shares = await _apiController.HousingShareGetForLocation(location).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _preparedShares = new PreparedShares(location, shares, DateTime.UtcNow);

            var share = SelectShareToApply(shares, location);
            if (share == null || (IsApplied && AppliedShareId == share.Id)) return;

            var load = Load.Begin(HousingLoadPhase.Fetching);
            try
            {
                var files = await LoadFilesAsync(share, load, token).ConfigureAwait(false);
                if (files == null) return;

                token.ThrowIfCancellationRequested();
                load.Enter(HousingLoadPhase.Placing, files.Count);
                ReplacePendingLoad(load);
                token.Register(load.Dispose);
                load = null;
            }
            finally
            {
                load?.Dispose();
            }
        }, token), token);
    }

    private void ReplacePendingLoad(HousingLoadTracker.Operation? load)
        => Interlocked.Exchange(ref _pendingLoad, load)?.Dispose();

    private List<HousingShareEntryDto>? TakePreparedShares(LocationInfo location)
    {
        var prepared = Interlocked.Exchange(ref _preparedShares, null);
        return prepared != null && LocationMatches(prepared.Location, location)
            && DateTime.UtcNow - prepared.FetchedUtc < PreparedSharesLifetime
            ? prepared.Shares
            : null;
    }

    // Garde défensif : n'appliquer que les shares dont la localisation correspond EXACTEMENT,
    // RoomId/DivisionId inclus (voir HousingScenarioManager pour le détail du bug "appliqué partout").
    private HousingShareEntryDto? SelectShareToApply(List<HousingShareEntryDto> shares, LocationInfo location)
    {
        var configuration = _configService.Current;
        return shares.Find(s => LocationMatches(s.Location, location)
            && !string.IsNullOrEmpty(s.OwnerUid)
            && !((configuration.PairSyncOverrides.TryGetValue(s.OwnerUid, out var pairOverride) ? pairOverride?.DisableHousingMods : null)
                ?? configuration.DefaultDisableHousingMods));
    }

    private async Task CheckAndApplyInternalAsync(LocationInfo location, CancellationToken token)
    {
        ProgressStatus = Loc.Get("HousingShare.Progress.Searching");

        var shares = TakePreparedShares(location)
            ?? await _apiController.HousingShareGetForLocation(location).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        shares.RemoveAll(s => !LocationMatches(s.Location, location));

        if (shares.Count == 0)
        {
            _logger.LogDebug("Aucun share housing trouvé pour cette localisation");

            // Supprimer le mod de la maison précédente pour éviter que ses textures
            // ne s'appliquent aux meubles vanilla de cette maison (même game paths).
            if (IsApplied)
            {
                _logger.LogInformation("Suppression du mod housing précédent (maison sans share)");
                await RemoveInstalledModAsync().ConfigureAwait(false);
                IsApplied = false;
                AppliedShareId = null;
                AppliedShareOwnerUid = null;

                await RedrawPreviouslyModdedFurnitureAsync().ConfigureAwait(false);
            }
            return;
        }

        var share = SelectShareToApply(shares, location);
        if (share == null)
        {
            _logger.LogInformation("Aucun share housing applicable pour cette localisation ({Count} ignoré(s))", shares.Count);
            return;
        }

        // Si le même share est déjà appliqué, ne pas re-appliquer
        if (IsApplied && AppliedShareId == share.Id)
        {
            _logger.LogInformation("Housing share {ShareId} déjà appliqué, skip", share.Id);
            return;
        }

        await ApplyAsync(share, token).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, string>?> LoadFilesAsync(HousingShareEntryDto share, HousingLoadTracker.Operation load, CancellationToken token)
    {
        ProgressStatus = Loc.Get("HousingShare.Progress.Fetching");
        load.Enter(HousingLoadPhase.Fetching);

        var modifiedUtc = share.UpdatedUtc ?? share.CreatedUtc;
        var cached = _contentCache.Find(share.Id, 0, modifiedUtc);
        if (cached == null)
        {
            var plaintext = await DownloadContentAsync(share.Id).ConfigureAwait(false);
            if (plaintext == null) return null;
            token.ThrowIfCancellationRequested();
            cached = _contentCache.Store(share.Id, 0, modifiedUtc, plaintext);
            _logger.LogInformation("Housing share {ShareId} récupéré", share.Id);
        }
        else
        {
            _logger.LogInformation("Housing share {ShareId} inchangé, repris du cache", share.Id);
        }

        if (cached.GetFreshFiles(DateTime.UtcNow) is { } known) return known;

        var content = ReadContent(cached.Content, share.Id);
        if (content == null)
        {
            _contentCache.Remove(share.Id);
            return null;
        }

        var files = await ResolveFilesAsync(content.Hashes, share.Id, load, token).ConfigureAwait(false);
        bool reusable = files.Count == content.Hashes.Count && !files.Values.Any(IsInsideGeneratedHousingMod);

        var incompleteFurniture = PruneIncompleteFurniture(content.Hashes.Keys.Concat(content.UnavailablePaths), files);
        if (incompleteFurniture > 0)
        {
            _logger.LogWarning("Housing share {ShareId} : {Count} meuble(s) incomplet(s) écarté(s), fichiers introuvables",
                share.Id, incompleteFurniture);
        }
        if (files.Count == 0)
        {
            _logger.LogWarning("Housing share {ShareId} : aucun meuble complet à appliquer", share.Id);
            LastError = Loc.Get("HousingShare.Error.DownloadFailed");
            return null;
        }

        if (reusable) cached.SetFiles(files, DateTime.UtcNow);
        return files;
    }

    private async Task<byte[]?> DownloadContentAsync(Guid shareId)
    {
        var payload = await _apiController.HousingShareDownload(shareId).ConfigureAwait(false);
        if (payload == null)
        {
            LastError = Loc.Get("HousingShare.Error.Unavailable");
            return null;
        }

        if (payload.CipherData == null || payload.Nonce == null || payload.Salt == null || payload.Tag == null)
        {
            _logger.LogWarning("Housing share {ShareId} : payload incomplet", shareId);
            LastError = Loc.Get("HousingShare.Error.Unavailable");
            return null;
        }

        byte[] key = ShareCryptoHelper.DeriveKey(payload.ShareId, payload.Salt);
        byte[] plaintext = new byte[payload.CipherData.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(payload.Nonce, payload.CipherData, payload.Tag, plaintext);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            _logger.LogWarning(ex, "Failed to decrypt housing share {ShareId}", shareId);
            LastError = Loc.Get("HousingShare.Error.DecryptFailed");
            return null;
        }

        return plaintext;
    }

    private ShareContent? ReadContent(byte[] plaintext, Guid shareId)
    {
        if (plaintext.Length < 2 || plaintext[0] != PayloadVersionFileTransfer)
        {
            _logger.LogWarning("Housing share {ShareId} : format de payload non pris en charge, application refusée", shareId);
            LastError = Loc.Get("HousingShare.Error.EmptyShare");
            return null;
        }

        ShareContent? content = null;
        try
        {
            content = ParseContent(plaintext, shareId);
        }
        catch (Exception ex) when (ex is MessagePackSerializationException or EndOfStreamException or OverflowException)
        {
            _logger.LogWarning(ex, "Housing share {ShareId} : payload illisible", shareId);
        }

        if (content == null) LastError = Loc.Get("HousingShare.Error.EmptyShare");
        return content;
    }

    private async Task ApplyAsync(HousingShareEntryDto share, CancellationToken token)
    {
        Guid shareId = share.Id;
        using var load = Load.Begin(HousingLoadPhase.Fetching);
        var modPaths = await LoadFilesAsync(share, load, token).ConfigureAwait(false);
        if (modPaths == null) return;

        load.Enter(HousingLoadPhase.Placing, modPaths.Count);
        ReplacePendingLoad(null);
        ProgressStatus = Loc.Get("HousingShare.Progress.CreatingMod");

        var modDirName = $"{HousingModPrefix}{shareId:N}";
        var stagingDir = await CreatePenumbraModAsync(shareId, modPaths, load, token).ConfigureAwait(false);
        if (stagingDir == null)
        {
            LastError = Loc.Get("HousingShare.Error.EmptyShare");
            return;
        }

        await RemoveInstalledModAsync().ConfigureAwait(false);
        IsApplied = false;
        AppliedShareId = null;
        AppliedShareOwnerUid = null;
        if (!PromoteStagedMod(stagingDir, modDirName))
        {
            LastError = Loc.Get("HousingShare.Error.EmptyShare");
            return;
        }

        ProgressStatus = Loc.Get("HousingShare.Progress.RegisteringMod");

        // Enregistrer le mod auprès de Penumbra et forcer un rechargement
        var addResult = await _penumbra.AddModAsync(_logger, modDirName).ConfigureAwait(false);
        var reloadResult = await _penumbra.ReloadModAsync(_logger, modDirName).ConfigureAwait(false);
        _logger.LogDebug("AddMod({ModDir}) = {AddResult}, ReloadMod = {ReloadResult}", modDirName, addResult, reloadResult);

        // Obtenir la Default collection pour activer le mod
        var defaultCollId = await _penumbra.GetDefaultCollectionIdAsync().ConfigureAwait(false);
        if (defaultCollId == null || defaultCollId.Value == Guid.Empty)
        {
            _logger.LogWarning("Penumbra Default collection non disponible");
            LastError = Loc.Get("HousingShare.Error.EmptyShare");
            return;
        }

        // Activer le mod dans la Default collection avec priorité haute
        var enableResult = await _penumbra.TrySetModEnabledAsync(_logger, defaultCollId.Value, modDirName, true).ConfigureAwait(false);
        var priorityResult = await _penumbra.TrySetModPriorityAsync(_logger, defaultCollId.Value, modDirName, 100).ConfigureAwait(false);
        _logger.LogDebug("TrySetModEnabled = {EnableResult}, TrySetModPriority = {PriorityResult}", enableResult, priorityResult);

        // Uniquement les meubles du partage : un redraw global fait sauter les revêtements
        // posés sur les cloisons, moddées ou non (issue #102).
        var redrawTarget = HousingFurnitureRedrawService.BuildTarget(modPaths.Keys);
        _appliedRedrawTarget = redrawTarget;
        _installedModDirName = modDirName;
        IsApplied = true;
        AppliedShareId = shareId;
        AppliedShareOwnerUid = share.OwnerUid;
        var appliedFurnitureCount = CountDistinctFurniture(modPaths.Keys);
        LastSuccess = string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingShare.Success.Applied"), appliedFurnitureCount);
        _logger.LogInformation("Housing share {ShareId} applied via Penumbra mod {ModDir} ({Count} furniture, {Files} files)",
            shareId, modDirName, appliedFurnitureCount, modPaths.Count);

        _mediator.Publish(new HousingModsAppliedMessage(new LocationInfo()));

        try
        {
            await ReloadAppliedFurnitureAsync(shareId, modPaths, redrawTarget, load, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ScheduleDelayedCleanup();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Échec du redraw des meubles, l'utilisateur devra re-entrer dans la maison");
            NotifyShare("HousingShare.Notification.ReenterForEffect", 6);
        }
    }

    // Forcer le rechargement des meubles via Penumbra (évite de sortir/re-entrer)
    private async Task ReloadAppliedFurnitureAsync(Guid shareId, IReadOnlyDictionary<string, string> modPaths,
        HousingFurnitureRedrawService.Target redrawTarget, HousingLoadTracker.Operation load, CancellationToken token)
    {
        ProgressStatus = Loc.Get("HousingShare.Progress.RedrawFurniture");
        await Task.Delay(500, token).ConfigureAwait(false);
        int redrawn = await _furnitureRedraw.RedrawAsync(redrawTarget).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        var pathRoots = modPaths.Keys
            .Select(p => string.Join('/', p.Split('/').Take(3)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _logger.LogInformation("Housing share appliqué : {Count} racine(s) de chemins → {Roots}",
            pathRoots.Count, string.Join(", ", pathRoots));

        // Rien de rechargé alors que le partage vise des meubles, ou fichiers qu'on ne sait
        // rattacher à aucun meuble : l'effet n'apparaîtra qu'au prochain chargement de la pièce.
        bool needsReenter = redrawTarget.HasUnmappedPaths || (redrawTarget.ModelKeys.Count > 0 && redrawn == 0);
        bool hasZoneDecor = modPaths.Keys.Any(p => p.StartsWith("bg/", StringComparison.OrdinalIgnoreCase));
        if (needsReenter)
        {
            _logger.LogInformation("Housing share {ShareId} : rechargement de la pièce nécessaire (non rattachés={Unmapped}, rechargés={Redrawn})",
                shareId, redrawTarget.HasUnmappedPaths, redrawn);
            NotifyShare("HousingShare.Notification.ReenterForEffect", 6);
        }
        if (hasZoneDecor)
        {
            _logger.LogInformation("Le share contient du décor de zone : rechargement de la maison nécessaire côté visiteur");
            NotifyShare("HousingShare.Notification.ReloadForDecor", 10);
        }
        if (!needsReenter && !hasZoneDecor) load.Complete();
    }

    private void NotifyShare(string messageKey, int seconds)
        => _mediator.Publish(new NotificationMessage(Loc.Get("HousingShare.Notification.ShareTitle"), Loc.Get(messageKey),
            NotificationType.Info, TimeSpan.FromSeconds(seconds)));

    public Task RemoveAppliedModsAsync()
    {
        return RunOperation(async () =>
        {
            if (!IsApplied) return;

            await RemoveInstalledModAsync().ConfigureAwait(false);

            IsApplied = false;
            AppliedShareId = null;
            AppliedShareOwnerUid = null;
            LastSuccess = Loc.Get("HousingShare.Success.Removed");
            _logger.LogInformation("Mod housing Penumbra supprimé");

            _mediator.Publish(new HousingModsRemovedMessage());
        });
    }

    // Après le retrait du mod : remet en vanilla les meubles qu'il modifiait, et eux seuls.
    public async Task RedrawPreviouslyModdedFurnitureAsync()
    {
        var target = _appliedRedrawTarget;
        _appliedRedrawTarget = HousingFurnitureRedrawService.Target.Empty;

        try
        {
            await Task.Delay(500).ConfigureAwait(false);
            await _furnitureRedraw.RedrawAsync(target).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Échec du redraw des meubles après suppression du mod housing");
        }
    }

    public Task RefreshAsync()
    {
        return RunOperation(InternalRefreshAsync);
    }

    public Task DeleteAsync(Guid shareId)
    {
        return RunOperation(async () =>
        {
            var result = await _apiController.HousingShareDelete(shareId).ConfigureAwait(false);
            if (!result)
            {
                LastError = Loc.Get("HousingShare.Error.DeleteRefused");
                return;
            }

            _ownShares.RemoveAll(s => s.Id == shareId);
            await InternalRefreshAsync().ConfigureAwait(false);
            LastSuccess = Loc.Get("HousingShare.Success.Deleted");
        });
    }

    // Lance un timer de 15 secondes pour supprimer le mod housing après avoir quitté une maison.
    // Annulé automatiquement si on entre dans un autre housing avant la fin.
    public void ScheduleDelayedCleanup()
    {
        if (!IsApplied) return;

        CancelDelayedCleanup();
        var cleanup = new CancellationTokenSource();
        var token = cleanup.Token;
        _cleanupDelayCts = cleanup;

        _logger.LogInformation("Nettoyage du mod housing programmé dans 15 secondes");
        _ = Task.Delay(TimeSpan.FromSeconds(15), token).ContinueWith(async t =>
        {
            if (t.IsCanceled) return;
            _logger.LogInformation("Timer de nettoyage housing expiré, suppression du mod");
            await RemoveAppliedModsAsync().ConfigureAwait(false);
        }, TaskScheduler.Default);
    }

    private void CancelDelayedCleanup()
    {
        var cleanup = Interlocked.Exchange(ref _cleanupDelayCts, null);
        if (cleanup == null) return;

        cleanup.Cancel();
        cleanup.Dispose();
        _logger.LogDebug("Timer de nettoyage housing annulé");
    }

    public void Dispose()
    {
        CancelDelayedCleanup();
        _fileDownloadManager?.Dispose();
        CleanupStaleMods();
    }

    // Nettoie les mods housing orphelins (sessions précédentes, crash).
    public void CleanupStaleMods()
    {
        try
        {
            var modRoot = _penumbra.GetModDirectoryRaw();
            if (string.IsNullOrEmpty(modRoot) || !Directory.Exists(modRoot)) return;

            foreach (var dir in Directory.GetDirectories(modRoot, $"{HousingModPrefix}*"))
            {
                var dirName = Path.GetFileName(dir);
                // Ne pas supprimer le mod actuellement installé
                if (string.Equals(dirName, _installedModDirName, StringComparison.Ordinal)) continue;

                _logger.LogInformation("Nettoyage du mod housing orphelin : {Dir}", dirName);
                try
                {
                    // Désenregistrer de Penumbra (ignoré si déjà absent)
                    _ = _penumbra.DeleteModAsync(_logger, dirName).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Impossible de désenregistrer le mod orphelin {Dir} de Penumbra", dirName);
                }

                try
                {
                    // Penumbra.DeleteMod peut déjà supprimer le répertoire, vérifier avant
                    if (Directory.Exists(dir))
                        Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Impossible de supprimer le répertoire orphelin {Dir}", dir);
                }
            }

            foreach (var dir in Directory.GetDirectories(modRoot, $"{StagingModPrefix}*"))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    _logger.LogInformation("Nettoyage du staging housing abandonné : {Dir}", Path.GetFileName(dir));
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Impossible de supprimer le staging orphelin {Dir}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erreur lors du nettoyage des mods housing orphelins");
        }
    }

    private ShareContent? ParseContent(byte[] plaintext, Guid shareId)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal);

        // Désérialiser sans le premier octet (version)
        var payloadBody = new ReadOnlyMemory<byte>(plaintext, 1, plaintext.Length - 1);
        if (!HasAcceptableEntryCount(payloadBody))
        {
            _logger.LogWarning("Housing share {ShareId} : nombre d'entrées invalide ou excessif", shareId);
            return null;
        }

        var rawMap = MessagePackSerializer.Deserialize<Dictionary<string, string>>(payloadBody, UntrustedPayloadOptions);

        if (rawMap == null || rawMap.Count == 0) return null;

        var hashMap = new Dictionary<string, string>(rawMap.Count, StringComparer.Ordinal);
        int rejectedPaths = 0, rejectedHashes = 0;
        foreach (var (gamePath, hash) in rawMap)
        {
            if (!HousingFurnitureScanner.IsHousingShareSafePath(gamePath))
            {
                rejectedPaths++;
                continue;
            }

            if (!HousingSharePathPolicy.IsValidFileHash(hash))
            {
                rejectedHashes++;
                expected.Add(gamePath);
                continue;
            }

            hashMap[gamePath] = hash;
        }

        if (rejectedPaths > 0 || rejectedHashes > 0)
        {
            _logger.LogWarning("Housing share {ShareId} : {Paths} chemin(s) et {Hashes} hash invalide(s) écartés avant résolution",
                shareId, rejectedPaths, rejectedHashes);
        }

        return hashMap.Count > 0 ? new ShareContent(hashMap, expected) : null;
    }

    private async Task<Dictionary<string, string>> ResolveFilesAsync(IReadOnlyDictionary<string, string> hashes, Guid shareId,
        HousingLoadTracker.Operation load, CancellationToken token)
    {
        var modPaths = new Dictionary<string, string>(hashes.Count, StringComparer.Ordinal);
        var fallbackPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var missingFiles = new Dictionary<string, FileReplacementData>(StringComparer.Ordinal);
        int staleGenerated = 0;

        load.Enter(HousingLoadPhase.CheckingFiles, hashes.Count);
        foreach (var (gamePath, hash) in hashes)
        {
            token.ThrowIfCancellationRequested();
            var cached = _fileCacheManager.GetFileCacheByHash(hash);
            var resolvedPath = cached?.ResolvedFilepath;
            bool usable = resolvedPath != null && File.Exists(resolvedPath);
            if (usable && IsInsideGeneratedHousingMod(resolvedPath!))
            {
                staleGenerated++;
                fallbackPaths[gamePath] = resolvedPath!;
                usable = false;
            }

            if (usable)
            {
                _fileCacheManager.MarkUsed(cached);
                modPaths[gamePath] = resolvedPath!;
            }
            else if (missingFiles.TryGetValue(hash, out var existing))
            {
                existing.GamePaths = [.. existing.GamePaths, gamePath];
            }
            else
            {
                missingFiles[hash] = new FileReplacementData { Hash = hash, GamePaths = [gamePath] };
            }
            load.Step();
        }

        _logger.LogInformation("[HousingResolve] Résolution : {Hits} en cache, {Misses} à télécharger (dont {Stale} issus du mod housing généré)",
            modPaths.Count, hashes.Count - modPaths.Count, staleGenerated);

        if (missingFiles.Count == 0) return modPaths;

        await DownloadMissingFilesAsync(missingFiles.Values.ToList(), shareId, load, token).ConfigureAwait(false);

        // Vérifier que les fichiers sont maintenant dans le cache
        foreach (var file in missingFiles.Values.SelectMany(m => m.GamePaths, (entry, gp) => (entry.Hash, GamePath: gp)))
        {
            var localFile = _fileCacheManager.GetFileCacheByHash(file.Hash)?.ResolvedFilepath;
            if (localFile != null && File.Exists(localFile))
            {
                modPaths[file.GamePath] = localFile;
            }
            else if (fallbackPaths.TryGetValue(file.GamePath, out var fallback) && File.Exists(fallback))
            {
                modPaths[file.GamePath] = fallback;
                _logger.LogInformation("Fichier {Hash} récupéré depuis le mod housing précédent pour {GamePath}", file.Hash, file.GamePath);
            }
            else
            {
                _logger.LogWarning("Fichier {Hash} toujours manquant après téléchargement pour {GamePath}", file.Hash, file.GamePath);
            }
        }

        return modPaths;
    }

    private async Task DownloadMissingFilesAsync(List<FileReplacementData> missing, Guid shareId,
        HousingLoadTracker.Operation load, CancellationToken token)
    {
        _fileDownloadManager ??= _fileDownloadManagerFactory.Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromMinutes(10));
        var progress = new FileDownloadStatus { TotalFiles = missing.Count };
        load.EnterDownload(progress);
        var downloadId = $"Housing_{shareId:N}";
        try
        {
            await _fileDownloadManager.InitiateDownloadList(downloadId, missing, cts.Token).ConfigureAwait(false);
            await _fileDownloadManager.DownloadFiles(downloadId, missing, cts.Token, progress).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Téléchargement des fichiers du housing share {ShareId} échoué", shareId);
        }
        token.ThrowIfCancellationRequested();
    }

    private static bool HasAcceptableEntryCount(ReadOnlyMemory<byte> payloadBody)
    {
        var reader = new MessagePackReader(payloadBody);
        return !reader.TryReadNil()
            && reader.TryReadMapHeader(out int count)
            && count > 0
            && count <= MaxPayloadEntries;
    }

    private static string? ExtractModDirName(string resolvedPath, string? modRoot)
    {
        if (string.IsNullOrEmpty(modRoot) || string.IsNullOrEmpty(resolvedPath)) return null;

        try
        {
            var relative = Path.GetRelativePath(modRoot, resolvedPath);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                return null;

            var separator = relative.IndexOfAny(PathSeparators);
            return separator > 0 ? relative[..separator] : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
    
    private static bool IsInsideGeneratedHousingMod(string path)
    {
        foreach (var segment in path.Split(PathSeparators))
        {
            if (segment.StartsWith(HousingModPrefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
    
    private static int PruneIncompleteFurniture(IEnumerable<string> expectedPaths, Dictionary<string, string> resolved)
    {
        var incomplete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gamePath in expectedPaths)
        {
            if (resolved.ContainsKey(gamePath)) continue;
            var key = HousingFurnitureScanner.ExtractFurnitureKey(gamePath);
            if (key != null) incomplete.Add(key);
        }

        if (incomplete.Count == 0) return 0;

        foreach (var gamePath in resolved.Keys.ToList())
        {
            var key = HousingFurnitureScanner.ExtractFurnitureKey(gamePath);
            if (key != null && incomplete.Contains(key))
                resolved.Remove(gamePath);
        }

        return incomplete.Count;
    }
    
    private async Task<string?> CreatePenumbraModAsync(Guid shareId, IReadOnlyDictionary<string, string> modPaths,
        HousingLoadTracker.Operation load, CancellationToken token)
    {
        var modRoot = _penumbra.GetModDirectoryRaw();
        if (string.IsNullOrEmpty(modRoot))
        {
            _logger.LogWarning("Impossible d'obtenir le répertoire de mods Penumbra");
            return null;
        }

        // Nom volontairement hors du pattern UmbraHousing_* pour que CleanupStaleMods ne l'emporte pas
        var modDir = Path.Combine(modRoot, $"{StagingModPrefix}{shareId:N}");

        // Re-création propre si le répertoire existe déjà
        if (Directory.Exists(modDir))
        {
            try { Directory.Delete(modDir, recursive: true); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Impossible de supprimer l'ancien répertoire {Dir}", modDir);
            }
        }

        Directory.CreateDirectory(modDir);

        // Écrire meta.json
        var meta = new
        {
            FileVersion = 3,
            Name = $"UmbraSync Housing - {shareId}",
            Author = "UmbraSync",
            Description = "Mod de meubles housing partagé via UmbraSync.",
            Version = "1.0.0",
            Website = "",
            ModTags = new[] { "UmbraSync", "Housing" }
        };
        var metaJson = JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(modDir, "meta.json"), metaJson).ConfigureAwait(false);

        // Créer les fichiers dans la structure miroir et construire le mapping pour default_mod.json
        var filesMapping = new Dictionary<string, string>(StringComparer.Ordinal);
        int copies = 0;

        foreach (var (gamePath, localFilePath) in modPaths)
        {
            if (token.IsCancellationRequested)
            {
                DeleteStaging(modDir);
                token.ThrowIfCancellationRequested();
            }

            if (!File.Exists(localFilePath))
            {
                _logger.LogWarning("Fichier source introuvable pour {GamePath}: {Path}", gamePath, localFilePath);
                continue;
            }

            if (!HousingSharePathPolicy.TryResolveInside(modDir, gamePath, out var targetPath))
            {
                _logger.LogWarning("Mod housing : chemin refusé, il sort du dossier du mod : {GamePath}", gamePath);
                continue;
            }

            try
            {
                var targetDir = Path.GetDirectoryName(targetPath);
                if (targetDir != null) Directory.CreateDirectory(targetDir);

                // Copie directe du fichier (les symlinks ne fonctionnent pas sous Wine/XIV on Mac)
                File.Copy(localFilePath, targetPath, overwrite: true);
                copies++;
                load.Step();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Impossible de copier {Source} vers {Target}", localFilePath, targetPath);
                continue;
            }

            // Clés et valeurs identiques : le fichier est placé dans le mod avec la même structure que le game path
            filesMapping[gamePath] = gamePath;
        }

        var droppedAfterCopy = PruneIncompleteFurniture(modPaths.Keys, filesMapping);
        if (droppedAfterCopy > 0)
        {
            _logger.LogWarning("Mod housing : {Count} meuble(s) écarté(s) après échec de copie", droppedAfterCopy);
        }

        _logger.LogInformation("Mod housing préparé : {Dir} ({Copies} fichiers copiés, {Total} dans le mapping)",
            Path.GetFileName(modDir), copies, filesMapping.Count);

        if (filesMapping.Count == 0)
        {
            DeleteStaging(modDir);
            return null;
        }

        // Écrire default_mod.json
        var defaultMod = new
        {
            Files = filesMapping,
            FileSwaps = new Dictionary<string, string>(StringComparer.Ordinal),
            Manipulations = Array.Empty<object>()
        };
        var defaultModJson = JsonSerializer.Serialize(defaultMod, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(modDir, "default_mod.json"), defaultModJson).ConfigureAwait(false);

        return modDir;
    }
    
    private void DeleteStaging(string stagingDir)
    {
        try
        {
            Directory.Delete(stagingDir, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Impossible de supprimer le staging {Dir}", Path.GetFileName(stagingDir));
        }
    }

    private bool PromoteStagedMod(string stagingDir, string modDirName)
    {
        var modRoot = _penumbra.GetModDirectoryRaw();
        if (string.IsNullOrEmpty(modRoot))
        {
            _logger.LogWarning("Impossible d'obtenir le répertoire de mods Penumbra pour la promotion du staging");
            return false;
        }

        var targetDir = Path.Combine(modRoot, modDirName);
        try
        {
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);

            Directory.Move(stagingDir, targetDir);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Impossible de promouvoir le mod housing {Staging} vers {Target}", stagingDir, targetDir);
            DeleteStaging(stagingDir);
            return false;
        }
    }

    // Supprime le mod housing installé de Penumbra et du disque.
    private async Task RemoveInstalledModAsync()
    {
        if (_installedModDirName == null) return;

        var modRoot = _penumbra.GetModDirectoryRaw();

        // Désenregistrer de Penumbra
        try
        {
            await _penumbra.DeleteModAsync(_logger, _installedModDirName).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erreur lors de la suppression du mod {Dir} de Penumbra", _installedModDirName);
        }

        // Supprimer le répertoire sur disque
        if (!string.IsNullOrEmpty(modRoot))
        {
            var modDir = Path.Combine(modRoot, _installedModDirName);
            if (Directory.Exists(modDir))
            {
                try
                {
                    Directory.Delete(modDir, recursive: true);
                    _logger.LogDebug("Répertoire mod supprimé : {Dir}", modDir);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Impossible de supprimer le répertoire {Dir}", modDir);
                }
            }
        }

        _installedModDirName = null;
    }

    private async Task InternalRefreshAsync()
    {
        var own = await _apiController.HousingShareGetOwn().ConfigureAwait(false);
        _ownShares.Clear();
        _ownShares.AddRange(own);
        LastSuccess = Loc.Get("HousingShare.Success.Refreshed");
    }

    private Task RunOperation(Func<Task> operation, CancellationToken token = default)
    {
        async Task Wrapper()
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
                ProgressStatus = null;
                ProgressPercent = 0f;
                await operation().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _logger.LogInformation("Chargement des meubles interrompu : logement quitté");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during housing share operation");
                LastError = ex.Message;
            }
            finally
            {
                ProgressStatus = null;
                ProgressPercent = 0f;
                _operationSemaphore.Release();
            }
        }

        var task = Wrapper();
        _currentTask = task;
        return task;
    }

    // Compte le nombre de meubles distincts à partir des chemins de jeu.
    private static int CountDistinctFurniture(IEnumerable<string> gamePaths)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in gamePaths)
        {
            var segments = path.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i].Length >= 3 && segments[i].Length <= 5
                    && int.TryParse(segments[i], System.Globalization.NumberStyles.None, null, out _))
                {
                    keys.Add(string.Join('/', segments[..(i + 1)]));
                    break;
                }
            }
        }
        return keys.Count;
    }

}
