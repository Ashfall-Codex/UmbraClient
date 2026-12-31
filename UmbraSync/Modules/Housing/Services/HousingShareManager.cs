using MessagePack;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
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
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.WebAPI.Files;
using UmbraSync.WebAPI.Files.Models;

namespace UmbraSync.Modules.Housing.Services;

public enum MissingFurniture
{
    Ask,
    Keep,
    Remove,
}

public sealed class HousingShareManager : IDisposable
{
    internal const string HousingModPrefix = HousingScanPolicy.GeneratedModPrefix;
    internal const int HousingModPriority = 100;
    private const string StagingModPrefix = "UmbraHousingStaging_";

    private static readonly char[] PathSeparators = ['/', '\\'];

    private const byte PayloadVersionFileTransfer = 1;
    private const int MaxPayloadEntries = 50_000;
    private const string UnavailableError = "HousingShare.Error.Unavailable";
    private const string NoAnswerError = "HousingScenario.Error.NoAnswer";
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
    private readonly ArrivalConsent _consent;
    private readonly NpcSceneFileResolver _fileSizes;
    private HousingRedrawTarget _appliedRedrawTarget = HousingRedrawTarget.Empty;
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private readonly LocalShareOffers<HousingShareEntryDto> _offers = new(s => s.Id);
    private volatile IReadOnlyList<HousingShareEntryDto> _ownShares = [];
    private FileDownloadManager? _fileDownloadManager;
    private string? _installedModDirName;
    private DateTime _appliedShareModifiedUtc;
    private bool _appliedNeedsReload;
    private volatile bool _recheckAfterCleanup;
    private readonly HousingGroundService _ground;
    private readonly HashSet<(Guid ShareId, DateTime ModifiedUtc)> _returnNotices = [];
    private Task? _currentTask;
    private CancellationTokenSource? _cleanupDelayCts;
    private static readonly TimeSpan PreparedSharesLifetime = TimeSpan.FromSeconds(30);
    private readonly HousingContentCache _contentCache;
    private PreparedShares? _preparedShares;
    private HousingLoadTracker.Operation? _pendingLoad;
    private ShownFurniture? _shown;

    private sealed record ShareContent(IReadOnlyDictionary<string, string> Hashes, IReadOnlyCollection<string> UnavailablePaths, IReadOnlyList<Vector3> Spots);
    private sealed record PreparedShares(LocationInfo Location, List<HousingShareEntryDto> Shares, DateTime FetchedUtc);
    public sealed record MissingFurnitureChoice(Guid ShareId, int Count);
    public sealed record ShownFurniture(Guid ShareId, Guid? PlaceId, IReadOnlyList<Vector3> Spots);

    public HousingShareManager(ILogger<HousingShareManager> logger, ApiController apiController,
        HousingFurnitureScanner scanner, IpcCallerPenumbra penumbra, MareMediator mediator,
        DalamudUtilService dalamudUtil,
        FileCacheManager fileCacheManager, FileUploadManager fileUploadManager,
        FileDownloadManagerFactory fileDownloadManagerFactory, UmbraConfigService configService,
        HousingFurnitureRedrawService furnitureRedraw, HousingContentStore contentStore, ArrivalConsent consent, NpcSceneFileResolver fileSizes, HousingGroundService ground)
    {
        _ground = ground;
        _contentCache = new HousingContentCache(contentStore, "furniture");
        _furnitureRedraw = furnitureRedraw;
        _consent = consent;
        _fileSizes = fileSizes;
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
    public HubSuccess? LastSuccess { get; private set; }
    public bool IsApplied { get; private set; }
    public Guid? AppliedShareId { get; private set; }
    public string? AppliedShareOwnerUid { get; private set; }
    public LocationInfo? AppliedLocation { get; private set; }
    public ShownFurniture? Shown => IsApplied && !IsCleanupPending ? _shown : null;
    public void ClearError() => LastError = null;
    public MissingFurnitureChoice? PendingChoice { get; private set; }
    public void DismissChoice() => PendingChoice = null;
    public IReadOnlyList<HousingShareEntryDto> AvailableHere => _offers.Available;
    public HousingLoadTracker Load { get; } = new();
    public bool IsApplyDeferred => _recheckAfterCleanup;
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

    private async Task<bool> IsOffOwnGroundAsync()
    {
        if (!await _ground.IsOffOwnSideAsync().ConfigureAwait(false)) return false;
        LastError = Loc.Get("HousingShare.Error.OffGround", HousingGroundService.ReachRange);
        return true;
    }

    private HashSet<Guid> OwnSharesAt(LocationInfo location)
        => [.. _ownShares.Where(s => LocationMatches(s.Location, location)).Select(s => s.Id)];

    private async Task<bool> CheckOwnSharesAsync(LocationInfo address, Guid? existingShareId)
    {
        var known = OwnSharesAt(address);
        if (!await InternalRefreshAsync().ConfigureAwait(false))
        {
            LastError = Loc.Get(NoAnswerError);
            return false;
        }
        if (known.SetEquals(OwnSharesAt(address)) && (existingShareId is not { } existing || _ownShares.Any(s => s.Id == existing))) return true;
        LastError = Loc.Get("Places.Error.SharesChanged");
        return false;
    }

    private async Task<Dictionary<string, string>?> ReadMissingAsync(HousingShareEntryDto share, Dictionary<string, string> scanned, bool outdoor)
    {
        var (cached, error) = await GetContentAsync(share, CancellationToken.None).ConfigureAwait(false);
        var online = cached == null ? null : ReadContent(cached.Content, share.Id);
        if (online != null) return HousingScanPolicy.MissingFrom(scanned, online.Hashes, outdoor);
        if (cached != null) _contentCache.Remove(share.Id);
        if (cached == null && !_apiController.IsConnected)
        {
            LastError = Loc.Get(NoAnswerError);
            return null;
        }
        _logger.LogWarning("Housing share {ShareId} : contenu en ligne illisible ({Error}), remplacement proposé", share.Id, error ?? "format");
        PendingChoice = new MissingFurnitureChoice(share.Id, 0);
        return null;
    }

    public async Task<bool> PublishAsync(LocationInfo location, string description, List<string> allowedIndividuals, List<string> allowedSyncshells, bool disableSourceMods = false,
        Guid? existingShareId = null, Guid? placeId = null, MissingFurniture missingFurniture = MissingFurniture.Ask)
    {
        bool isPublished = false;
        await RunOperation(async () =>
        {
            PendingChoice = null;
            if (!_dalamudUtil.IsInHousingMode)
            {
                LastError = Loc.Get("HousingShare.Error.NotInHousingMode");
                return;
            }

            if (LocalSharePolicy.PublishAddress(location) is not { } address || !LocalSharePolicy.CanHoldFurniture(address))
            {
                LastError = Loc.Get("HousingShare.Notification.NeedDistrict");
                return;
            }

            bool outdoor = OutdoorAreas.IsOutdoor(address);
            if (outdoor && await IsOffOwnGroundAsync().ConfigureAwait(false)) return;
            if (!await CheckOwnSharesAsync(address, existingShareId).ConfigureAwait(false)) return;
            var collectedPaths = _scanner.GetCollectedPaths();
            var modPaths = collectedPaths.Where(p => HousingSharePathPolicy.BelongsTo(p.Key, outdoor)).ToDictionary(StringComparer.Ordinal);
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
            if (outdoor)
            {
                incompleteMods.UnionWith(_scanner.GetIndoorModDirectories());
                foreach (string indoorPath in collectedPaths.Where(p => !modPaths.ContainsKey(p.Key)).Select(p => p.Value))
                {
                    if (ExtractModDirName(indoorPath, modRoot) is { } indoorMod) incompleteMods.Add(indoorMod);
                }
            }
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
            var replacedShare = _ownShares.FirstOrDefault(s => s.Id == existingShareId);
            if (replacedShare != null && missingFurniture != MissingFurniture.Remove)
            {
                if (await ReadMissingAsync(replacedShare, hashPaths, outdoor).ConfigureAwait(false) is not { } missing) return;
                if (missing.Count > 0 && missingFurniture == MissingFurniture.Ask)
                {
                    PendingChoice = new MissingFurnitureChoice(replacedShare.Id, HousingScanPolicy.CountFurniture(missing.Keys));
                    return;
                }
                foreach (var (gamePath, hash) in missing) hashPaths[gamePath] = hash;
            }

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
                _logger.LogWarning("PublishAsync : {Count} fichier(s) non envoyé(s), publication annulée", missingLocally.Count);
                var refused = missingLocally.Where(h => _fileCacheManager.GetFileCacheByHash(h) != null).ToHashSet(StringComparer.Ordinal);
                var refusedMods = contributingMods.Where(m => hashPaths.TryGetValue(m.Key, out string? hash) && refused.Contains(hash)).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase);
                LastError = refused.Count > 0
                    ? Loc.Get("HousingShare.Error.Refused", refused.Count, string.Join(", ", refusedMods))
                    : Loc.Get("HousingShare.Error.NotSent", missingLocally.Count);
                return;
            }

            // Sérialiser avec préfixe de version v1
            ProgressStatus = Loc.Get("HousingShare.Progress.Applying");
            ProgressPercent = 0.80f;
            if (outdoor && await IsOffOwnGroundAsync().ConfigureAwait(false)) return;
            var spots = outdoor
                ? await _furnitureRedraw.LocateOnPlotAsync(HousingRedrawTarget.Build(hashPaths.Keys, outdoor), address.TerritoryId).ConfigureAwait(false)
                : [];
            byte[] dataBytes = [PayloadVersionFileTransfer, .. MessagePackSerializer.Serialize(hashPaths), .. HousingShareSpots.Write(spots)];

            var shareId = replacedShare?.Id ?? Guid.NewGuid();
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
                Location = address,
                Description = description,
                CipherData = cipher,
                Nonce = nonce,
                Salt = salt,
                Tag = tag,
                AllowedIndividuals = allowedIndividuals,
                AllowedSyncshells = allowedSyncshells,
                PlaceId = placeId,
            };

            await _apiController.HousingShareUpload(uploadDto).ConfigureAwait(false);
            if (!await InternalRefreshAsync().ConfigureAwait(false) || _ownShares.FirstOrDefault(s => s.Id == shareId) is not { } sent
                || (replacedShare != null && ModifiedUtcOf(sent) == ModifiedUtcOf(replacedShare)))
            {
                LastError = Loc.Get(NoAnswerError);
                return;
            }
            isPublished = true;
            // Compter ce qui part réellement dans le share, pas ce que le scan avait collecté :
            // les meubles incomplets viennent d'en être écartés.
            var furnitureCount = CountDistinctFurniture(hashPaths.Keys);

            // Arrêter le scan après la publication
            _scanner.StopScan();

            string message = string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingShare.Success.Published"), furnitureCount);
            LastSuccess = HubSuccess.For(message, description);
            var sourceNotes = new List<string>();
            _logger.LogInformation("Housing share {ShareId} uploaded with {Count} furniture items ({Files} files, {Hashes} unique hashes)",
                shareId, furnitureCount, hashPaths.Count, hashList.Count);

            // Désactivation des mods sources si demandé (le mod reste sur disque mais est désactivé dans Penumbra)
            if (disableSourceMods)
            {
                var sourceMods = _scanner.GetSourceHousingModDirectories();
                if (outdoor) sourceMods = sourceMods.Where(m => contributingMods.Values.Contains(m, StringComparer.OrdinalIgnoreCase)).ToList();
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
                            RememberDisabledMods(shareId, disabledMods);
                            sourceNotes.Add(string.Format(CultureInfo.CurrentCulture,
                                Loc.Get("HousingShare.SourceMod.Disabled"), string.Join(", ", disabledMods)));
                        }
                        if (keptMods.Count > 0)
                        {
                            sourceNotes.Add(string.Format(CultureInfo.CurrentCulture,
                                Loc.Get("HousingShare.SourceMod.KeptActive"), string.Join(", ", keptMods)));
                        }
                    }
                }
            }

            if (AppliedShareId == shareId) _mediator.Publish(new PlacesChangedMessage());
            LastSuccess = HubSuccess.For(message, [description, .. sourceNotes]);
            _mediator.Publish(new NotificationMessage(
                Loc.Get("HousingShare.Notification.ShareTitle"),
                string.Join(" ", sourceNotes.Prepend(message)),
                NotificationType.Success,
                TimeSpan.FromSeconds(sourceNotes.Count > 0 ? 12 : 4)));
        }).ConfigureAwait(false);
        return isPublished;
    }

    private void RememberDisabledMods(Guid shareId, List<string> disabledMods)
    {
        var remembered = _configService.Current.HousingShareDisabledMods;
        string key = shareId.ToString("N");
        remembered[key] = remembered.TryGetValue(key, out var known)
            ? [.. known.Union(disabledMods, StringComparer.OrdinalIgnoreCase)]
            : [.. disabledMods];
        _configService.Save();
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

            _ownShares = [.. _ownShares.Select(s => s.Id == shareId ? updated : s)];

            LastSuccess = HubSuccess.For(Loc.Get("HousingShare.Success.Updated"), updated.Description);
            _logger.LogInformation("Housing share {ShareId} visibility updated", shareId);
        });
    }

    // Vérifie si un share housing existe pour cette localisation et l'applique le cas échéant.
    // Englobe toute la logique (recherche API + skip + download + apply + nettoyage).
    public async Task<bool> CheckAndApplyForLocationAsync(LocationInfo location, CancellationToken token = default)
    {
        location = LocalSharePolicy.PublishAddress(location) ?? location;

        bool isSettled = false;
        await RunOperation(() => Task.Run(async () =>
        {
            try
            {
                isSettled = await CheckAndApplyInternalAsync(location, token).ConfigureAwait(false);
            }
            finally
            {
                ReplacePendingLoad(null);
                _mediator.Publish(new LocalSharesListedMessage(PlaceElement.Furniture));
            }
        }, token), token).ConfigureAwait(false);
        return isSettled;
    }

    public Task PrepareForLocationAsync(LocationInfo location, CancellationToken token)
    {
        location = LocalSharePolicy.PublishAddress(location) ?? location;
        if (!_apiController.IsConnected || _configService.Current.DefaultDisableHousingMods) return Task.CompletedTask;

        return RunOperation(() => Task.Run(async () =>
        {
            ProgressStatus = Loc.Get("HousingShare.Progress.Searching");
            var shares = await _apiController.HousingShareReadForLocation(location).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (shares == null) return;
            _preparedShares = new PreparedShares(location, shares, DateTime.UtcNow);

            var share = SelectShareToApply(SharesEnabledAt(shares, location));
            if (share == null || IsAlreadyApplied(share)) return;

            var load = Load.Begin(HousingLoadPhase.Fetching, outdoor: OutdoorAreas.IsOutdoor(location));
            try
            {
                var files = await LoadFilesAsync(share, load, token).ConfigureAwait(false);
                if (files is not { Count: > 0 }) return;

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

    public void ForgetPreparedShares() => Interlocked.Exchange(ref _preparedShares, null);

    private static DateTime ModifiedUtcOf(HousingShareEntryDto share) => share.UpdatedUtc ?? share.CreatedUtc;

    private bool IsAlreadyApplied(HousingShareEntryDto share)
        => IsApplied && AppliedShareId == share.Id && _appliedShareModifiedUtc == ModifiedUtcOf(share);

    // Garde défensif : n'appliquer que les shares dont la localisation correspond EXACTEMENT,
    // RoomId/DivisionId inclus (voir HousingScenarioManager pour le détail du bug "appliqué partout").
    private List<HousingShareEntryDto> SharesEnabledAt(List<HousingShareEntryDto> shares, LocationInfo location)
        => shares.FindAll(s => LocationMatches(s.Location, location) && !string.IsNullOrEmpty(s.OwnerUid) && !IsDisabledForOwner(s.OwnerUid));

    private bool IsDisabledForOwner(string? ownerUid)
    {
        var configuration = _configService.Current;
        return (configuration.PairSyncOverrides.TryGetValue(ownerUid ?? string.Empty, out var pairOverride) ? pairOverride?.DisableHousingMods : null)
            ?? configuration.DefaultDisableHousingMods;
    }

    private HousingShareEntryDto? SelectShareToApply(List<HousingShareEntryDto> enabled)
        => LocalSharePolicy.Select(enabled, _offers.Chosen, s => s.IsOwner || _consent.IsAccepted(s.Id, ModifiedUtcOf(s)), s => s.CreatedUtc);

    public void LeaveLocation() => _offers.Clear();

    public async Task ShowAvailableAsync(Guid shareId)
    {
        if (_offers.Choose(shareId) is not { } choice) return;
        _consent.Accept(shareId, ModifiedUtcOf(choice.Share));
        foreach (var other in AvailableHere.Where(s => s.Id != shareId)) _consent.Release(other.Id);

        using var showing = _consent.LinkLoad(shareId, choice.Token);
        var token = showing.Token;
        bool isSettled = false;
        await RunOperation(() => Task.Run(async () =>
        {
            try
            {
                if (!AvailableHere.Any(s => s.Id == shareId)) isSettled = true;
                else if (IsAlreadyApplied(choice.Share))
                {
                    CancelDelayedCleanup();
                    isSettled = true;
                }
                else isSettled = await ApplyAsync(choice.Share, token, choice.Token).ConfigureAwait(false);
            }
            finally
            {
                if (AppliedShareId != shareId) _offers.Forget(shareId);
            }
        }, token), token).ConfigureAwait(false);
        if (!isSettled && !token.IsCancellationRequested) _mediator.Publish(new ShareUnsettledMessage(PlaceElement.Furniture));
    }

    public Task HideAsync(Guid shareId)
        => RunOperation(async () =>
        {
            _offers.Forget(shareId);
            if (!IsApplied || AppliedShareId != shareId) return;
            CancelDelayedCleanup();
            await RemoveAppliedInternalAsync().ConfigureAwait(false);
            await RedrawPreviouslyModdedFurnitureAsync().ConfigureAwait(false);
        });

    public async Task<bool> IsReadableAsync(Guid shareId, CancellationToken token)
        => await ReadSilentlyAsync(async () =>
        {
            if (AvailableHere.FirstOrDefault(s => s.Id == shareId) is not { } share) return null;
            var (cached, _) = await GetContentAsync(share, token).ConfigureAwait(false);
            return cached == null ? null : ReadContent(cached.Content, shareId);
        }, token).ConfigureAwait(false) != null;

    public Task<IReadOnlyDictionary<string, long>?> MeasureAsync(Guid shareId, CancellationToken token)
        => ReadSilentlyAsync(async () =>
        {
            if (AvailableHere.FirstOrDefault(s => s.Id == shareId) is not { } share) return null;
            var (cached, _) = await GetContentAsync(share, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (cached == null) return null;
            if (cached.GetFreshFiles(DateTime.UtcNow) != null) return new Dictionary<string, long>(StringComparer.Ordinal);
            if (ReadContent(cached.Content, shareId) is not { } content) return null;
            var wanted = content.Hashes.GroupBy(f => f.Value, f => f.Key, StringComparer.Ordinal)
                .Select(g => new FileReplacementData { Hash = g.Key, GamePaths = [.. g] }).ToList();
            return await _fileSizes.MeasureMissingAsync($"HousingSize_{shareId:N}", wanted, token).ConfigureAwait(false);
        }, token);

    public Task<IReadOnlyList<Vector3>?> LocateAsync(Guid shareId, CancellationToken token)
        => ReadSilentlyAsync<IReadOnlyList<Vector3>>(async () =>
        {
            if (AvailableHere.FirstOrDefault(s => s.Id == shareId) is not { } share) return null;
            var (cached, error) = await GetContentAsync(share, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (cached != null) return ReadContent(cached.Content, shareId)?.Spots ?? [];
            return string.Equals(error, UnavailableError, StringComparison.Ordinal) ? null : [];
        }, token);

    private async Task<bool> CheckAndApplyInternalAsync(LocationInfo location, CancellationToken token)
    {
        ProgressStatus = Loc.Get("HousingShare.Progress.Searching");

        var shares = TakePreparedShares(location)
            ?? await _apiController.HousingShareReadForLocation(location).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        bool wasRead = shares != null;
        if (shares == null)
        {
            _logger.LogDebug("Partages de meubles du lieu illisibles, nouvelle lecture à venir");
            shares = [.. AvailableHere];
            if (!IsApplied || (IsAppliedAt(location) && !IsDisabledForOwner(AppliedShareOwnerUid)))
            {
                _offers.Offer(location, SharesEnabledAt(shares, location), token);
                return false;
            }
        }

        var enabled = SharesEnabledAt(shares, location);
        _offers.Offer(location, enabled.FindAll(s => !s.IsOwner), token);
        var share = SelectShareToApply(enabled);
        if (IsAppliedAt(location) && IsDisabledForOwner(AppliedShareOwnerUid)) await RemoveAppliedHereAsync().ConfigureAwait(false);
        if (share == null && IsApplied && !IsCleanupPending && enabled.Exists(s => s.Id == AppliedShareId)) return true;
        if (share == null)
        {
            _logger.LogDebug("Aucun share housing applicable pour cette localisation ({Count} reçu(s))", shares.Count);

            // Supprimer le mod de la maison précédente pour éviter que ses textures
            // ne s'appliquent aux meubles vanilla de cette maison (même game paths).
            if (IsApplied && !StaysUntilCleanup(location)) await RemoveAppliedHereAsync().ConfigureAwait(false);
            return wasRead;
        }

        // Si le même share est déjà appliqué, ne pas re-appliquer
        if (IsAlreadyApplied(share))
        {
            CancelDelayedCleanup();
            _logger.LogInformation("Housing share {ShareId} déjà appliqué, skip", share.Id);
            return wasRead;
        }

        if (IsCleanupPending && AppliedLocation is { } left && FurnitureRetentionPolicy.WaitsForReturn(left, location, _appliedNeedsReload))
        {
            _recheckAfterCleanup = true;
            _logger.LogInformation("Housing share {ShareId} en attente : le logement quitté garde ses meubles le temps d'y revenir", share.Id);
            return wasRead;
        }

        using var showing = _consent.LinkLoad(share.Id, token);
        try
        {
            return await ApplyAsync(share, showing.Token, token).ConfigureAwait(false) && wasRead;
        }
        catch (OperationCanceledException) when (showing.IsCancellationRequested && !token.IsCancellationRequested)
        {
            _logger.LogInformation("Affichage des meubles {ShareId} coupé pendant le chargement", share.Id);
            return wasRead;
        }
    }

    private async Task RemoveAppliedHereAsync()
    {
        CancelDelayedCleanup();
        _logger.LogInformation("Suppression du mod housing appliqué (aucun share applicable ici)");
        await RemoveInstalledModAsync().ConfigureAwait(false);
        IsApplied = false;
        AppliedShareId = null;
        AppliedShareOwnerUid = null;

        await RedrawPreviouslyModdedFurnitureAsync().ConfigureAwait(false);
    }

    private async Task<(HousingContentCache.Entry? Content, string? Error)> GetContentAsync(HousingShareEntryDto share, CancellationToken token)
    {
        var modifiedUtc = ModifiedUtcOf(share);
        var cached = _contentCache.Find(share.Id, 0, modifiedUtc);
        if (cached == null)
        {
            token.ThrowIfCancellationRequested();
            var (plaintext, error) = await DownloadContentAsync(share.Id).ConfigureAwait(false);
            if (plaintext == null) return (null, error);
            cached = _contentCache.Store(share.Id, 0, modifiedUtc, plaintext);
            _logger.LogInformation("Housing share {ShareId} récupéré", share.Id);
        }
        else
        {
            _logger.LogInformation("Housing share {ShareId} inchangé, repris du cache", share.Id);
        }
        return (cached, null);
    }

    private async Task<IReadOnlyDictionary<string, string>?> LoadFilesAsync(HousingShareEntryDto share, HousingLoadTracker.Operation load, CancellationToken token)
    {
        ProgressStatus = Loc.Get("HousingShare.Progress.Fetching");
        load.Enter(HousingLoadPhase.Fetching);

        var (cached, error) = await GetContentAsync(share, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (cached == null)
        {
            LastError = Loc.Get(error ?? UnavailableError);
            return null;
        }

        if (cached.GetFreshFiles(DateTime.UtcNow) is { } known) return known;

        var content = ReadContent(cached.Content, share.Id);
        if (content == null)
        {
            _contentCache.Remove(share.Id);
            LastError = Loc.Get("HousingShare.Error.EmptyShare");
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
            return files;
        }

        if (reusable) cached.SetFiles(files, DateTime.UtcNow);
        return files;
    }

    private async Task<(byte[]? Plaintext, string? Error)> DownloadContentAsync(Guid shareId)
    {
        var payload = await _apiController.HousingShareDownload(shareId).ConfigureAwait(false);
        if (payload == null) return (null, UnavailableError);

        if (payload.CipherData == null || payload.Nonce == null || payload.Salt == null || payload.Tag == null)
        {
            _logger.LogWarning("Housing share {ShareId} : payload incomplet", shareId);
            return (null, UnavailableError);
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
            return (null, "HousingShare.Error.DecryptFailed");
        }

        return (plaintext, null);
    }

    private IReadOnlyList<Vector3> SpotsOf(HousingShareEntryDto share)
        => _contentCache.Find(share.Id, 0, ModifiedUtcOf(share)) is { } cached ? ReadContent(cached.Content, share.Id)?.Spots ?? [] : [];

    private ShareContent? ReadContent(byte[] plaintext, Guid shareId)
    {
        if (plaintext.Length < 2 || plaintext[0] != PayloadVersionFileTransfer)
        {
            _logger.LogWarning("Housing share {ShareId} : format de payload non pris en charge, application refusée", shareId);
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

        return content;
    }

    private async Task<bool> ApplyAsync(HousingShareEntryDto share, CancellationToken token, CancellationToken visit)
    {
        Guid shareId = share.Id;
        using var load = Load.Begin(HousingLoadPhase.Fetching, outdoor: OutdoorAreas.IsOutdoor(share.Location));
        var modPaths = await LoadFilesAsync(share, load, token).ConfigureAwait(false);
        if (modPaths is not { Count: > 0 }) return modPaths == null;

        load.Enter(HousingLoadPhase.Placing, modPaths.Count);
        ReplacePendingLoad(null);
        ProgressStatus = Loc.Get("HousingShare.Progress.CreatingMod");

        var modDirName = $"{HousingModPrefix}{shareId:N}";
        var stagingDir = await CreatePenumbraModAsync(shareId, modPaths, load, token).ConfigureAwait(false);
        if (stagingDir == null)
        {
            LastError = Loc.Get("HousingShare.Error.EmptyShare");
            return true;
        }

        CancelDelayedCleanup();
        var replacedTarget = IsApplied ? _appliedRedrawTarget : HousingRedrawTarget.Empty;
        await RemoveInstalledModAsync().ConfigureAwait(false);
        IsApplied = false;
        AppliedShareId = null;
        AppliedShareOwnerUid = null;
        if (!PromoteStagedMod(stagingDir, modDirName))
        {
            LastError = Loc.Get("HousingShare.Error.EmptyShare");
            return true;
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
            return true;
        }

        // Activer le mod dans la Default collection avec priorité haute
        var enableResult = await _penumbra.TrySetModEnabledAsync(_logger, defaultCollId.Value, modDirName, true).ConfigureAwait(false);
        var priorityResult = await _penumbra.TrySetModPriorityAsync(_logger, defaultCollId.Value, modDirName, HousingModPriority).ConfigureAwait(false);
        _logger.LogDebug("TrySetModEnabled = {EnableResult}, TrySetModPriority = {PriorityResult}", enableResult, priorityResult);

        // Uniquement les meubles du partage : un redraw global fait sauter les revêtements
        // posés sur les cloisons, moddées ou non (issue #102).
        var redrawTarget = HousingRedrawTarget.Build(modPaths.Keys, OutdoorAreas.IsOutdoor(share.Location));
        replacedTarget = replacedTarget.Without(redrawTarget);
        _appliedRedrawTarget = redrawTarget;
        _installedModDirName = modDirName;
        _shown = new ShownFurniture(shareId, share.PlaceId, SpotsOf(share));
        IsApplied = true;
        AppliedShareId = shareId;
        AppliedShareOwnerUid = share.OwnerUid;
        AppliedLocation = share.Location;
        _appliedShareModifiedUtc = ModifiedUtcOf(share);
        _appliedNeedsReload = true;
        var appliedFurnitureCount = CountDistinctFurniture(modPaths.Keys);
        LastSuccess = HubSuccess.For(string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingShare.Success.Applied"), appliedFurnitureCount), share.Description) with { IsDisplay = true };
        _logger.LogInformation("Housing share {ShareId} applied via Penumbra mod {ModDir} ({Count} furniture, {Files} files)",
            shareId, modDirName, appliedFurnitureCount, modPaths.Count);

        _mediator.Publish(new HousingModsAppliedMessage(new LocationInfo()));

        try
        {
            await ReloadAppliedFurnitureAsync(shareId, modPaths, redrawTarget, replacedTarget, load, visit).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (visit.IsCancellationRequested)
        {
            ScheduleDelayedCleanup();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Échec du redraw des meubles, l'utilisateur devra revenir sur place");
            NotifyReload(redrawTarget.Outdoor);
        }
        return true;
    }

    // Forcer le rechargement des meubles via Penumbra (évite de sortir/re-entrer)
    private async Task ReloadAppliedFurnitureAsync(Guid shareId, IReadOnlyDictionary<string, string> modPaths,
        HousingRedrawTarget redrawTarget, HousingRedrawTarget replacedTarget, HousingLoadTracker.Operation load, CancellationToken token)
    {
        ProgressStatus = Loc.Get("HousingShare.Progress.RedrawFurniture");
        await Task.Delay(500, token).ConfigureAwait(false);
        int redrawn = await _furnitureRedraw.RedrawAsync(redrawTarget).ConfigureAwait(false);
        await _furnitureRedraw.RedrawAsync(replacedTarget).ConfigureAwait(false);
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
        _appliedNeedsReload = needsReenter || hasZoneDecor;
        if (needsReenter)
        {
            _logger.LogInformation("Housing share {ShareId} : rechargement de la pièce nécessaire (non rattachés={Unmapped}, rechargés={Redrawn})",
                shareId, redrawTarget.HasUnmappedPaths, redrawn);
            NotifyReload(redrawTarget.Outdoor);
        }
        else if (hasZoneDecor && redrawTarget.Outdoor)
        {
            NotifyReload(outdoor: true);
        }
        if (hasZoneDecor && !redrawTarget.Outdoor)
        {
            _logger.LogInformation("Le share contient du décor de zone : rechargement de la maison nécessaire côté visiteur");
            NotifyShare("HousingShare.Notification.ReloadForDecor", 10);
        }
        if (!needsReenter && !hasZoneDecor) load.Complete();
    }

    private void NotifyReload(bool outdoor)
    {
        if (!outdoor) NotifyShare("HousingShare.Notification.ReenterForEffect", 6);
        else if (AppliedShareId is { } shareId && _returnNotices.Add((shareId, _appliedShareModifiedUtc)))
            NotifyShare("HousingShare.Notification.ReturnToDistrict", 6);
    }

    private void NotifyShare(string messageKey, int seconds)
        => _mediator.Publish(new NotificationMessage(Loc.Get("HousingShare.Notification.ShareTitle"), Loc.Get(messageKey),
            NotificationType.Info, TimeSpan.FromSeconds(seconds)));

    public Task RemoveAppliedModsAsync()
    {
        return RunOperation(async () =>
        {
            _offers.ForgetChoice();
            CancelDelayedCleanup();
            await RemoveAppliedInternalAsync().ConfigureAwait(false);
        });
    }

    private async Task RemoveAppliedInternalAsync()
    {
        if (!IsApplied) return;

        await RemoveInstalledModAsync().ConfigureAwait(false);

        IsApplied = false;
        AppliedShareId = null;
        AppliedShareOwnerUid = null;
        LastSuccess = HubSuccess.For(Loc.Get("HousingShare.Success.Removed"));
        _logger.LogInformation("Mod housing Penumbra supprimé");

        _mediator.Publish(new HousingModsRemovedMessage());
    }

    // Après le retrait du mod : remet en vanilla les meubles qu'il modifiait, et eux seuls.
    public async Task RedrawPreviouslyModdedFurnitureAsync()
    {
        var target = _appliedRedrawTarget;
        _appliedRedrawTarget = HousingRedrawTarget.Empty;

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
        return RunOperation(async () =>
        {
            await InternalRefreshAsync().ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("HousingShare.Success.Refreshed"), Loc.Get("HousingShare.Success.Refreshed.Count", _ownShares.Count));
        });
    }

    public async Task<bool> RefreshSilentlyAsync()
    {
        await _operationSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            return await InternalRefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lecture silencieuse des partages de meubles en échec");
            return false;
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    public Task DeleteAsync(Guid shareId)
    {
        return RunOperation(async () =>
        {
            string? description = _ownShares.FirstOrDefault(s => s.Id == shareId)?.Description;
            var result = await _apiController.HousingShareDelete(shareId).ConfigureAwait(false);
            if (!result)
            {
                if (await InternalRefreshAsync().ConfigureAwait(false) && !_ownShares.Any(s => s.Id == shareId)) LastSuccess = HubSuccess.For(Loc.Get("HousingShare.Success.Refreshed"));
                else LastError = Loc.Get("HousingShare.Error.DeleteRefused");
                return;
            }

            if (_configService.Current.HousingShareDisabledMods.Remove(shareId.ToString("N"))) _configService.Save();
            _ownShares = [.. _ownShares.Where(s => s.Id != shareId)];
            await InternalRefreshAsync().ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("HousingShare.Success.Deleted"), description);
        });
    }

    public bool IsCleanupPending => Volatile.Read(ref _cleanupDelayCts) != null;

    private bool StaysUntilCleanup(LocationInfo location)
        => IsCleanupPending && AppliedLocation is { } applied && FurnitureRetentionPolicy.CanStayAt(applied, location);

    public void KeepAppliedAt(LocationInfo location)
    {
        if (IsAppliedAt(location)) CancelDelayedCleanup();
    }

    private bool IsAppliedAt(LocationInfo location) => IsApplied && AppliedLocation is { } applied && LocationMatches(applied, location);

    public void ScheduleDelayedCleanup()
    {
        if (!IsApplied || AppliedLocation is not { } applied) return;

        var cleanup = new CancellationTokenSource();
        var token = cleanup.Token;
        if (Interlocked.CompareExchange(ref _cleanupDelayCts, cleanup, null) != null)
        {
            cleanup.Dispose();
            return;
        }

        var delay = FurnitureRetentionPolicy.AfterLeaving(applied, _appliedNeedsReload);
        _logger.LogInformation("Nettoyage du mod housing programmé dans {Delay} secondes", (int)delay.TotalSeconds);
        _ = CleanupAfterDelayAsync(cleanup, delay, token);
    }

    private async Task CleanupAfterDelayAsync(CancellationTokenSource cleanup, TimeSpan delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            bool recheck = false;
            await RunOperation(async () =>
            {
                if (Interlocked.CompareExchange(ref _cleanupDelayCts, null, cleanup) != cleanup) return;
                cleanup.Dispose();
                recheck = _recheckAfterCleanup;
                _recheckAfterCleanup = false;
                _logger.LogInformation("Délai de nettoyage housing expiré, suppression du mod");
                await RemoveAppliedInternalAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (recheck) _mediator.Publish(new HousingFurnitureRecheckMessage());
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Nettoyage du mod housing annulé");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nettoyage différé du mod housing en échec");
        }
    }

    private void CancelDelayedCleanup()
    {
        var cleanup = Interlocked.Exchange(ref _cleanupDelayCts, null);
        if (cleanup == null) return;

        _recheckAfterCleanup = false;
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

        var rawMap = MessagePackSerializer.Deserialize<Dictionary<string, string>>(payloadBody, UntrustedPayloadOptions, out int mapLength);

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

        return hashMap.Count > 0 ? new ShareContent(hashMap, expected, HousingShareSpots.Read(payloadBody[mapLength..])) : null;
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
    
    internal static bool IsInsideGeneratedHousingMod(string path)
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

    private async Task<bool> InternalRefreshAsync()
    {
        var own = await _apiController.HousingShareReadOwn().ConfigureAwait(false);
        if (own == null) return false;
        _ownShares = [.. own];
        return true;
    }

    private async Task<T?> ReadSilentlyAsync<T>(Func<Task<T?>> read, CancellationToken token) where T : class
    {
        await _operationSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Lecture silencieuse d'un partage de meubles en échec");
            return null;
        }
        finally
        {
            _operationSemaphore.Release();
        }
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
                _logger.LogInformation("Chargement des meubles interrompu : lieu quitté ou affichage coupé");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during housing share operation");
                LastError = Loc.Get("HousingScenario.Error.Unexpected");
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
