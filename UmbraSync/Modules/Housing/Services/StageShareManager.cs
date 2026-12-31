using Microsoft.Extensions.Logging;
using Stagehand.Api;
using Stagehand.Definitions;
using Stagehand.Definitions.ModResources;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UmbraSync.API.Data;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.FileCache;
using UmbraSync.Interop.Ipc;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Configurations;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.PlayerData.Factories;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
using UmbraSync.Utils;
using UmbraSync.WebAPI.Files;
using UmbraSync.WebAPI.Files.Models;
using UmbraSync.WebAPI.SignalR;

namespace UmbraSync.Modules.Housing.Services;

public sealed partial class StageShareManager : IDisposable
{
    public const int MaxStageNameLength = 128;
    public const int MaxDescriptionLength = 1024;
    private const int MaxDefinitionJsonBytes = 8 * 1024 * 1024;
    private const int MaxFileCount = 2048;
    private const long MaxModBytes = 500L << 20;
    private const long MaxModFileBytes = 118L << 20;
    private const int MaxCipherBytes = 16 * 1024 * 1024;
    private const string DefaultStagesFolderName = "Stages";
    private const string UnavailableError = "Stages.Error.Unavailable";
    private const string UnreadableError = "DecorCatalog.Error.ContentUnreadable";

    public enum AppliedStageSource
    {
        Location,
        Catalog,
    }

    public sealed record AppliedStage(Guid ShareId, string OwnerUid, string StageName, bool Visible, AppliedStageSource Source = AppliedStageSource.Location,
        long Epoch = 0, ShownStageNpcs? Npcs = null, string ContentHash = "", DateTime ModifiedUtc = default, int Territory = 0)
    {
        public IReadOnlyList<Vector3> Spots { get; init; } = [];
        public Guid? PlaceId { get; init; }
        public IReadOnlyList<string> SwitchKeys { get; init; } = [];
        public int MissingFiles { get; init; }
        public string? Title { get; init; }
    }

    internal sealed record BuildResult(StageSharePlaintextV1? Plaintext, string? Path, int Skipped, string? ErrorKey, string? ErrorDetail = null,
        int NpcCount = 0, int NpcFileCount = 0, long NpcModBytes = 0, string FileHash = "", bool CanOverride = false);

    private sealed record NpcBuild(byte[]? Block, IReadOnlyList<string> Hashes, int Count, long ModBytes, string? Error = null);

    private readonly ILogger<StageShareManager> _logger;
    private readonly ApiController _apiController;
    private readonly IpcCallerStagehand _stagehand;
    private readonly IpcCallerPenumbra _penumbra;
    private readonly FileCacheManager _fileCacheManager;
    private readonly FileUploadManager _fileUploadManager;
    private readonly FileDownloadManagerFactory _fileDownloadManagerFactory;
    private readonly UmbraConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly MareMediator _mediator;
    private readonly DecorNpcStore _decorNpcStore;
    private readonly NpcTextureLightener _textureLightener;
    private readonly ArrivalConsent _consent;
    private readonly NpcSceneFileResolver _fileSizes;
    private readonly HousingLoads _loads;
    private readonly HousingContentCache _contents = new();
    private readonly HousingVisitScope _downloads = new();
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private volatile IReadOnlyList<StageShareEntryDto> _ownShares = [];
    private readonly RepublishTracker _republish = new();
    private readonly ConcurrentDictionary<Guid, byte> _pendingNpcLoss = new();
    private readonly Lock _stateLock = new();
    private IReadOnlyList<AppliedStage> _appliedStages = [];
    private IReadOnlyList<StageShareEntryDto> _availableStages = [];
    private IReadOnlyList<StageShareEntryDto> _ownStagesHere = [];
    private FileDownloadManager? _fileDownloadManager;
    private Task? _currentTask;
    private string? _stagesFolderHint;
    private volatile IReadOnlyList<ShownStageNpcs> _shownNpcs = [];
    private long _locationEpoch;
    private long _leftEpoch;
    private long _arrivedAt;
    private long _ownReadEpoch = -1;
    private long _ownCheckedEpoch = -1;
    private string? _ownError;
    private volatile OwnDecorChoice _ownChoice = OwnDecorChoice.None;
    private bool _disposed;

    private readonly HousingGroundService _ground;

    public StageShareManager(ILogger<StageShareManager> logger, ApiController apiController, IpcCallerStagehand stagehand,
        IpcCallerPenumbra penumbra, FileCacheManager fileCacheManager, FileUploadManager fileUploadManager,
        FileDownloadManagerFactory fileDownloadManagerFactory, UmbraConfigService configService, DalamudUtilService dalamudUtil, MareMediator mediator,
        DecorNpcStore decorNpcStore, NpcTextureLightener textureLightener, ArrivalConsent consent, NpcSceneFileResolver fileSizes, HousingLoads loads, HousingGroundService ground)
    {
        _ground = ground;
        _logger = logger;
        _apiController = apiController;
        _stagehand = stagehand;
        _penumbra = penumbra;
        _fileCacheManager = fileCacheManager;
        _fileUploadManager = fileUploadManager;
        _fileDownloadManagerFactory = fileDownloadManagerFactory;
        _configService = configService;
        _dalamudUtil = dalamudUtil;
        _mediator = mediator;
        _decorNpcStore = decorNpcStore;
        _textureLightener = textureLightener;
        _consent = consent;
        _fileSizes = fileSizes;
        _loads = loads;
    }

    public IReadOnlyList<StageShareEntryDto> OwnShares => _ownShares;
    public IReadOnlyList<AppliedStage> AppliedStages => _appliedStages;
    public IReadOnlyList<ShownStageNpcs> ShownNpcs => _shownNpcs;
    public IReadOnlyList<AppliedStage> ShownStages
    {
        get
        {
            lock (_stateLock) return [.. _appliedStages.Where(a => a.Visible && a.Epoch >= _leftEpoch)];
        }
    }
    public event Action<Guid>? Displaced;
    public bool ShowsSeveral => _configService.Current.StageShowSeveral;
    public int MaxShown => ShowsSeveral ? DecorLimitPolicy.MaxShown : 1;
    public bool HasRoomForOwn => ShowsSeveral ? _appliedStages.Count(a => a.Visible) < MaxShown : !ShowsOthersDecor;
    public long LocationEpoch => Interlocked.Read(ref _locationEpoch);
    public IReadOnlyList<StageShareEntryDto> AvailableStages => _availableStages;
    public IReadOnlyList<StageShareEntryDto> OwnStagesHere => _stagehand.APIAvailable ? _ownStagesHere : [];
    public OwnDecorChoice OwnChoice => _stagehand.APIAvailable ? _ownChoice : OwnDecorChoice.None;
    public bool IsOwnPending
    {
        get
        {
            long arrival = Interlocked.Read(ref _leftEpoch);
            return _stagehand.APIAvailable && _apiController.IsConnected
                && (Interlocked.Read(ref _ownReadEpoch) < arrival || (_ownStagesHere.Count > 0 && Interlocked.Read(ref _ownCheckedEpoch) < arrival));
        }
    }
    public bool IsOwnMasked => _appliedStages.Any(a => !a.Visible && IsOwnHere(a));
    public bool IsStagehandEditorOpen => _stagehand.IsEditorOpen();
    public bool ShowsOthersDecor => _appliedStages.Any(a => a.Visible && !IsOwnHere(a));
    public static long EditTimestamp => System.Diagnostics.Stopwatch.GetTimestamp();
    public StageLocationDto? AppliedLocation { get; private set; }
    public bool IsBusy => _currentTask is { IsCompleted: false };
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
    public HubSuccess? LastSuccess { get; private set; }
    public string? ProgressStatus { get; private set; }
    public float ProgressPercent { get; private set; }
    public bool IsStagehandAvailable => _stagehand.APIAvailable;
    public bool IsStagehandOutdated => _stagehand.IsOutdated;
    public string StagehandUnavailableReason => _stagehand.DescribeUnavailability();
    public static int SupportedFormatVersion => StageDefinition.CurrentFormatVersion;

    public void NotifyLocationLeft()
    {
        lock (_stateLock)
        {
            _leftEpoch = Interlocked.Increment(ref _locationEpoch);
            _shownNpcs = [];
        }
        _downloads.Renew();
        _mediator.Publish(new StageNpcsChangedMessage());
    }

    public void NotifyArrival() => Interlocked.Exchange(ref _arrivedAt, Environment.TickCount64);

    public void EndSilence(Guid placeId)
    {
        foreach (var share in _ownShares.Concat(_ownStagesHere).Where(s => s.PlaceId == placeId)) _consent.EndSilence(share.Id);
    }

    public void NotifyZoneSwitching() => AbandonDisplays();

    private void AbandonDisplays()
    {
        lock (_stateLock)
        {
            Interlocked.Increment(ref _locationEpoch);
        }
        _downloads.Renew();
    }

    private bool IsCurrentEpoch(long epoch) => LocationEpoch == epoch;

    private bool TryCommitStages(Func<IReadOnlyList<AppliedStage>, IReadOnlyList<AppliedStage>> update, long? epoch = null)
    {
        bool changed;
        lock (_stateLock)
        {
            if (epoch != null && epoch.Value != _locationEpoch) return false;
            _appliedStages = update(_appliedStages);
            List<ShownStageNpcs> shown = [.. _appliedStages.Where(a => a.Visible && a.Epoch >= _leftEpoch).Select(a => a.Npcs).OfType<ShownStageNpcs>()];
            changed = !shown.SequenceEqual(_shownNpcs);
            _shownNpcs = shown;
        }
        if (changed) _mediator.Publish(new StageNpcsChangedMessage());
        return true;
    }

    public Task<StageLocationDto?> GetLocationAsync() => _stagehand.GetLocationAsync();

    public Task<LocalStageDefinition[]> GetLocalStagesAsync() => _stagehand.GetLocalStageDefinitionsAsync();

    public string? ResolveLocalStagePath(LocalStageDefinition stage)
    {
        if (string.IsNullOrWhiteSpace(stage.Filename)) return null;
        if (Path.IsPathRooted(stage.Filename)) return stage.Filename;

        string? firstCandidate = null;
        foreach (string? folder in CandidateStageFolders())
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string candidate = Path.Combine(folder, stage.Filename);
            firstCandidate ??= candidate;
            if (File.Exists(candidate)) return candidate;
        }
        return firstCandidate;
    }

    private IEnumerable<string?> CandidateStageFolders()
    {
        yield return _configService.Current.StagehandStagesPathOverride;
        yield return _stagesFolderHint;
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        yield return string.IsNullOrEmpty(documents) ? null : Path.Combine(documents, DefaultStagesFolderName);
    }

    public void MarkLocalStageEdited(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        try
        {
            _stagesFolderHint = Path.GetDirectoryName(fullPath) ?? _stagesFolderHint;
        }
        catch (ArgumentException)
        {
            return;
        }

        MarkSourceEdited(fullPath, EditTimestamp);
        NoteSessionEdit(fullPath);
    }

    public void MarkSourceEdited(string fullPath, long changedAt)
    {
        _republish.Mark(_configService.Current.StageShareSourceFiles, fullPath, changedAt);
        _republish.Mark(LinkedFiles(), fullPath, changedAt);
        _republish.Mark(_configService.Current.DecorCatalogSourceFiles, fullPath, changedAt);
    }

    public bool IsRepublishPending(Guid id) => _republish.IsPending(id);

    public long? EditedAt(Guid id) => _republish.EditedAt(id);

    public void MarkPublished(Guid id, string path, long startedAt) => _republish.MarkPublished(id, path, startedAt);

    public void ForgetEdits(Guid id) => _republish.Forget(id);

    public string? GetSourceFile(Guid shareId)
    {
        if (FindLink(shareId) is { } link) return link.Path;
        return !_delegatedToMe.Any(s => s.Id == shareId) && _configService.Current.StageShareSourceFiles.TryGetValue(shareId.ToString(), out string? path) ? path : null;
    }

    public Task PublishAsync(LocalStageDefinition stage, StageLocationDto location, string description,
        List<string> allowedIndividuals, List<string> allowedSyncshells, Guid? existingShareId = null, bool allowNpcLoss = false,
        Guid? placeId = null, bool overwrite = false, string? acceptedProblem = null, CancellationToken ct = default)
    {
        return RunOperation(async () =>
        {
            var request = new StageShareUploadRequestDto
            {
                ShareId = existingShareId ?? Guid.NewGuid(),
                Location = location,
                Description = description,
                AllowedIndividuals = allowedIndividuals,
                AllowedSyncshells = allowedSyncshells,
                PlaceId = placeId,
            };
            PublishedDecor? published = null;
            if (existingShareId == null && await _ground.FindCreationRefusalAsync(PlaceKey.From(location), "Places.Ui.Decor.NotHere", "Places.Ui.Decor.NotOwner").ConfigureAwait(false) is { } refusal)
            {
                LastError = refusal;
                return;
            }
            if (existingShareId is { } existing)
            {
                if (RefuseInSession(existing)) return;
                DismissEditPrompts(existing);
                _pendingNpcLoss.TryRemove(existing, out _);
                if (!await PrepareOwnUpdateAsync(request, stage, overwrite).ConfigureAwait(false)) return;
                if (!allowNpcLoss && !HasLocalNpcs(stage))
                {
                    var online = await ReadOnlineAsync(existing).ConfigureAwait(false);
                    bool isKept = KeepsOnlineNpcs(existing, stage);
                    if (online.Content == null && isKept)
                    {
                        LastError = Loc.Get(online.Error ?? UnavailableError);
                        return;
                    }
                    if (online.Content is { NpcBlock.Length: > 0 } content)
                    {
                        if (!isKept || !StageWorkingCopy.IsNeutral(content))
                        {
                            _pendingNpcLoss[existing] = 0;
                            return;
                        }
                        published = new PublishedDecor(string.Empty, content.NpcBlock, [], IsDelegated: false);
                    }
                }
            }

            await PublishInternalAsync(stage, request, published, ct, acceptedProblem, problem => PublishAsync(stage, location, description, allowedIndividuals, allowedSyncshells,
                existingShareId, allowNpcLoss, placeId, overwrite, problem, ct), isCreation: existingShareId == null).ConfigureAwait(false);
        });
    }

    private bool KeepsOnlineNpcs(Guid shareId, LocalStageDefinition stage)
        => ResolveLocalStagePath(stage) is { } path && FindLink(shareId) is { IsRetrieved: true } link
            && StageWorkingCopy.IsSamePath(link.Path, path) && _decorNpcStore.FindBySource(path) == null;

    private async Task PublishInternalAsync(LocalStageDefinition stage, StageShareUploadRequestDto request, PublishedDecor? published, CancellationToken ct,
        string? acceptedProblem = null, Func<string, Task>? publishAnyway = null, bool isCreation = false)
    {
        Guid shareId = request.ShareId;
        string scope = _apiController.AccountScope;
        long startedAt = EditTimestamp;
        string? localNpcs = LocalNpcHashOf(ResolveLocalStagePath(stage));
        string? author = isCreation ? await _ground.GetCharacterNameAsync().ConfigureAwait(false) : null;
        var build = await BuildPlaintextAsync(stage, request.Location, ct, published, acceptedProblem,
            isCreation || request.IsDelegated ? null : () => ReadPublishedSpotsAsync(shareId), shareId).ConfigureAwait(false);
        if (build.Plaintext == null || build.Path == null)
        {
            LastError = build.ErrorDetail ?? Loc.Get(build.ErrorKey ?? "Stages.Error.ParseFailed");
            if (build is { CanOverride: true, ErrorDetail: { } problem } && publishAnyway != null) PublishAnyway = () => publishAnyway(problem);
            return;
        }

        ProgressStatus = Loc.Get("Stages.Progress.Publishing");
        ProgressPercent = 0.80f;

        if (!TrySeal(request, build.Plaintext)) return;

        ct.ThrowIfCancellationRequested();
        var result = await SendAsync(request).ConfigureAwait(false);
        if (result is not { Status: StageSharePublishStatus.Success })
        {
            ReportPublishFailure(shareId, result, request.IsDelegated, isCreation);
            await InternalRefreshAsync().ConfigureAwait(false);
            return;
        }

        ShareAuthors.Remember(_configService, shareId, author);
        var link = StageWorkingCopy.Find(_configService.Current.StageShareLinks, shareId, scope);
        bool isSameFile = link != null && StageWorkingCopy.IsSamePath(link.Path, build.Path);
        SaveLink(new StageShareLink
        {
            ShareId = shareId,
            Scope = scope,
            Path = build.Path,
            OriginalPath = isSameFile ? link!.OriginalPath : null,
            FileHash = build.FileHash,
            NpcHash = StageWorkingCopy.NpcHashOf(build.Plaintext.NpcBlock),
            LocalNpcHash = localNpcs,
            BaseRevision = result.ContentRevision >= 0 ? result.ContentRevision : null,
            IsDelegated = request.IsDelegated,
            IsRetrieved = isSameFile && link!.IsRetrieved,
        });
        MarkPublished(shareId, build.Path, startedAt);
        if (published == null && _unsentNpcs.TryGetValue(build.Path, out long npcsChangedAt) && npcsChangedAt <= startedAt) _unsentNpcs.TryRemove(new(build.Path, npcsChangedAt));
        await SaveBaseAsync(shareId, build.FileHash, build.Plaintext).ConfigureAwait(false);

        await InternalRefreshAsync().ConfigureAwait(false);
        string message = build.Skipped > 0
            ? string.Format(CultureInfo.CurrentCulture, Loc.Get("Stages.Success.PublishedSkipped"), build.Plaintext.ModFiles.Count(f => f.IsFile), build.Skipped)
            : string.Format(CultureInfo.CurrentCulture, Loc.Get("Stages.Success.Published"), build.Plaintext.ModFiles.Count(f => f.IsFile));
        string npcs = DescribePublishedNpcs(build);
        LastSuccess = HubSuccess.For(message, build.Plaintext.StageName, npcs);
        _mediator.Publish(new NotificationMessage(Loc.Get("Stages.Notification.Title"), message + npcs, PublishedNotificationType(build)));
    }

    private bool TrySeal(StageShareUploadRequestDto request, StageSharePlaintextV1 plaintext)
    {
        byte[] dataBytes = StageSharePayloadCodec.Encode(plaintext);
        if (dataBytes.Length > MaxCipherBytes)
        {
            LastError = Loc.Get("Stages.Error.TooLarge");
            return false;
        }

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] key = ShareCryptoHelper.DeriveKey(request.ShareId, salt);
        byte[] cipher = new byte[dataBytes.Length];
        byte[] tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, dataBytes, cipher, tag);
        }

        request.Description = Truncate(request.Description, MaxDescriptionLength);
        request.CipherData = cipher;
        request.Nonce = nonce;
        request.Salt = salt;
        request.Tag = tag;
        request.StageName = plaintext.StageName;
        request.StageFormatVersion = plaintext.StageFormatVersion;
        return true;
    }

    public bool IsNpcLossPending(Guid shareId) => _pendingNpcLoss.ContainsKey(shareId);

    public void DismissNpcLoss(Guid shareId) => _pendingNpcLoss.TryRemove(shareId, out _);

    public bool HasLocalNpcs(LocalStageDefinition stage)
        => ResolveLocalStagePath(stage) is { } path && _decorNpcStore.FindBySource(path) is { Scene.Entries.Count: > 0 };

    internal void ReportProgress(string? status, float percent)
    {
        ProgressStatus = status;
        ProgressPercent = percent;
    }

    internal static string DescribePublishedNpcs(BuildResult build)
    {
        if (build.NpcCount == 0) return string.Empty;
        string text = " " + Loc.Get("DecorNpc.Publish.Included", build.NpcCount, UiSharedService.ByteToString(build.NpcModBytes));
        return build.NpcModBytes > StageNpcLimits.WarnModBytes ? text + " " + Loc.Get("DecorNpc.Publish.Heavy") : text;
    }

    internal static NotificationType PublishedNotificationType(BuildResult build)
        => build.NpcModBytes > StageNpcLimits.WarnModBytes ? NotificationType.Warning : NotificationType.Info;

    internal async Task<BuildResult> BuildPlaintextAsync(LocalStageDefinition stage, StageLocationDto? location, CancellationToken ct, PublishedDecor? published = null,
        string? acceptedProblem = null, Func<Task<IReadOnlyList<Vector3>?>>? readAuthorSpots = null, Guid shareId = default)
    {
        if (!_stagehand.APIAvailable)
            return new BuildResult(null, null, 0, "Stages.Error.StagehandMissing");

        string? path = ResolveLocalStagePath(stage);
        if (path == null || !File.Exists(path))
            return new BuildResult(null, null, 0, "Stages.Error.FileNotFound");

        ProgressStatus = Loc.Get("Stages.Progress.Reading");
        ProgressPercent = 0.05f;

        string text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
            using var validation = new MemoryStream(Encoding.UTF8.GetBytes(text));
            if (root is not JsonObject || !StageDefinition.TryParseJSONStream(validation, out StageDefinition? parsed) || parsed == null)
                root = null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        {
            _logger.LogWarning(ex, "Stage local illisible");
            root = null;
        }

        if (root == null)
            return new BuildResult(null, path, 0, "Stages.Error.ParseFailed");

        bool isDelegated = published is { IsDelegated: true };
        float scale = stage.UniformScale <= 0f ? 1f : stage.UniformScale;
        if (published != null && !StageWorkingCopy.IsNeutral(stage.Translation, stage.Rotation, scale))
            return new BuildResult(null, path, 0, "Stages.Edit.Error.Moved");

        List<GroundElement> elements = [.. StageSpots.ObjectsOf(root, stage.Translation, stage.Rotation, scale).Select(p => new GroundElement(string.Empty, [p]))];
        if (published == null && _decorNpcStore.FindBySource(path)?.Scene is { } decorScene) elements.AddRange(decorScene.Entries.ToArray().Select(StageNpcTransform.ToGround));
        if (elements.Count == 0) elements.Add(new GroundElement(string.Empty, [stage.Translation]));
        if (await _ground.FindProblemAsync(location is { } at ? PlaceKey.From(at) : null, elements,
                isDelegated ? "Stages.Edit.Error.TooFar" : null, published?.Spots, "Stages.Error.NotHere", "Stages.Error.OtherArea", acceptedProblem, readAuthorSpots, shareId).ConfigureAwait(false) is { } problem)
            return new BuildResult(null, path, 0, null, problem.Message, CanOverride: problem.CanOverride);

        var npcs = published == null ? await BuildNpcsAsync(path, stage, location, ct).ConfigureAwait(false) : new NpcBuild(published.NpcBlock, [], 0, 0);
        if (npcs.Error != null)
            return new BuildResult(null, path, 0, null, npcs.Error);

        int formatVersion = StageDefinitionRewriter.ReadFormatVersion(root);
        string stageName = StageDefinitionRewriter.ReadStageName(root);
        if (string.IsNullOrWhiteSpace(stageName)) stageName = stage.Name;
        if (string.IsNullOrWhiteSpace(stageName)) stageName = Path.GetFileNameWithoutExtension(path);
        if (isDelegated && !string.IsNullOrWhiteSpace(published!.StageName))
        {
            stageName = published.StageName;
            StageDefinitionRewriter.WriteStageName(root, stageName);
        }
        stageName = Truncate(stageName, MaxStageNameLength);

        ProgressStatus = Loc.Get("Stages.Progress.Importing");
        ProgressPercent = 0.10f;

        var files = new List<StageShareModRef>();
        int skipped = 0;
        var resources = StageDefinitionRewriter.EnumerateResources(root);
        for (int i = 0; i < resources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var resource = resources[i];
            ProgressPercent = 0.10f + 0.20f * i / Math.Max(1, resources.Count);
            if (StageDefinitionRewriter.IsGameSwap(resource))
            {
                StageDefinitionRewriter.RemoveResource(resource);
                if (IsSafeGamePath(resource.GamePath) && StageDefinitionRewriter.ReadGameSource(resource.Node) is { } source && IsSafeGamePath(source))
                    files.Add(new StageShareModRef { GamePath = resource.GamePath, ModpackId = resource.ModpackId, SourceGamePath = source });
                else
                    skipped++;
                continue;
            }

            (string Hash, long Size)? imported = IsSafeGamePath(resource.GamePath)
                ? await Task.Run(() => ImportResource(resource), ct).ConfigureAwait(false)
                : null;
            StageDefinitionRewriter.RemoveResource(resource);
            if (imported == null)
            {
                skipped++;
                continue;
            }

            files.Add(new StageShareModRef { Hash = imported.Value.Hash, Size = imported.Value.Size, GamePath = resource.GamePath, ModpackId = resource.ModpackId });
        }

        if (isDelegated && skipped > 0)
            return new BuildResult(null, path, skipped, null, Loc.Get("Stages.Edit.Error.UnreadableResources", skipped));
        if (files.Count > MaxFileCount)
            return new BuildResult(null, path, skipped, "Stages.Error.TooLarge");

        var lightTextures = await _textureLightener.LightenModsAsync(files, published?.KnownFiles ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            p => ReportProgress(Loc.Get("DecorNpc.Progress.Textures", p.Done, p.Total), 0.30f + 0.05f * p.Done / p.Total), ct).ConfigureAwait(false);
        var hashes = files.Where(f => f.IsFile).Select(f => f.Hash).ToHashSet(StringComparer.Ordinal);
        if (files.Find(f => f.Size > MaxModFileBytes) is { } largeFile)
            return new BuildResult(null, path, skipped, null, Loc.Get("Stages.Error.ModFileTooLarge", Path.GetFileName(largeFile.GamePath), MaxModFileBytes >> 20));
        if (files.Sum(f => f.Size) > MaxModBytes)
            return new BuildResult(null, path, skipped, null, Loc.Get("Stages.Error.ModsTooLarge", MaxModBytes >> 20));

        if (hashes.Count > 0)
        {
            ProgressStatus = Loc.Get("Stages.Progress.Uploading");
            ProgressPercent = 0.35f;
            var uploadProgress = new Progress<string>(status => ProgressStatus = status);
            var missingLocally = await _fileUploadManager.UploadFiles([.. hashes], uploadProgress, ct).ConfigureAwait(false);
            if (missingLocally.Count > 0)
            {
                _logger.LogWarning("{Count} fichiers manquants localement lors de l'envoi du Stage", missingLocally.Count);
                return new BuildResult(null, path, skipped, "Stages.Error.UploadFailed",
                    string.Format(CultureInfo.CurrentCulture, Loc.Get("Stages.Error.UploadFailed"), missingLocally.Count));
            }
        }

        var plaintext = new StageSharePlaintextV1
        {
            StageName = stageName,
            StageFormatVersion = formatVersion,
            DefinitionJson = root.ToJsonString(),
            Translation = [stage.Translation.X, stage.Translation.Y, stage.Translation.Z],
            Rotation = [stage.Rotation.X, stage.Rotation.Y, stage.Rotation.Z, stage.Rotation.W],
            UniformScale = stage.UniformScale,
            ModFiles = files,
            LightTextures = lightTextures,
            NpcBlock = npcs.Block,
        };
        if (Encoding.UTF8.GetByteCount(plaintext.DefinitionJson) > MaxDefinitionJsonBytes)
            return new BuildResult(null, path, skipped, "Stages.Error.TooLarge");

        string? npcUploadError = await UploadNpcFilesAsync(npcs.Hashes.Where(h => !hashes.Contains(h)).ToList(), ct).ConfigureAwait(false);
        if (npcUploadError != null)
            return new BuildResult(null, path, skipped, null, npcUploadError);

        return new BuildResult(plaintext, path, skipped, null, NpcCount: npcs.Count, NpcFileCount: npcs.Hashes.Count, NpcModBytes: npcs.ModBytes,
            FileHash: StageWorkingCopy.HashOf(text));
    }

    private async Task<NpcBuild> BuildNpcsAsync(string path, LocalStageDefinition stage, StageLocationDto? location, CancellationToken ct)
    {
        var scene = _decorNpcStore.FindBySource(path)?.Scene;
        HousingNpcEntry[] entries = scene == null ? [] : [.. scene.Entries];
        if (scene == null || entries.Length == 0) return new NpcBuild(null, [], 0, 0);
        if (location is not { } place) return RefuseNpcs(Loc.Get("Stages.Publish.Blocked.Location"));
        if (!DecorNpcPolicy.CanPublishAt(scene, place.TerritoryId, IsIndoor(place))) return RefuseNpcs(Loc.Get("DecorNpc.Error.OtherPlace"));

        ProgressStatus = Loc.Get("DecorNpc.Progress.Preparing");
        float scale = stage.UniformScale <= 0f ? 1f : stage.UniformScale;
        var precheck = await Task.Run(() => StageNpcCodec.Encode(entries, stage.Translation, stage.Rotation, scale, place.TerritoryId, 0), ct).ConfigureAwait(false);
        if (precheck.Block == null) return RefuseInvalidNpcs(precheck.Error);

        var npcs = await _textureLightener.LightenAsync(entries, scene.LightTextures, playerOnly: true,
            p => ReportProgress(Loc.Get("DecorNpc.Progress.Textures", p.Done, p.Total), (float)p.Done / p.Total), ct).ConfigureAwait(false);
        entries = [.. npcs.Entries];

        return await Task.Run(() =>
        {
            var hashes = NpcSceneFileResolver.CollectFiles(entries).Keys.ToList();
            long modBytes = 0;
            int missing = 0;
            foreach (string hash in hashes)
            {
                ct.ThrowIfCancellationRequested();
                var cached = _fileCacheManager.GetFileCacheByHash(hash);
                if (cached != null && File.Exists(cached.ResolvedFilepath))
                    modBytes += new FileInfo(cached.ResolvedFilepath).Length;
                else
                    missing++;
            }

            if (missing > 0)
            {
                _logger.LogWarning("Publication refusée : {Count} fichiers de mods de PNJ introuvables localement", missing);
                return RefuseNpcs(Loc.Get("DecorNpc.Error.MissingFiles", missing));
            }

            var encoded = StageNpcCodec.Encode(entries, stage.Translation, stage.Rotation, scale, place.TerritoryId, modBytes);
            return encoded.Block == null
                ? RefuseInvalidNpcs(encoded.Error)
                : new NpcBuild(encoded.Block, hashes, encoded.Count, modBytes);
        }, ct).ConfigureAwait(false);
    }

    private NpcBuild RefuseInvalidNpcs(StageNpcBuildError error)
    {
        _logger.LogWarning("Publication refusée : PNJ non conformes ({Error})", error);
        return RefuseNpcs(DescribeNpcError(error));
    }

    private async Task<string?> UploadNpcFilesAsync(List<string> hashes, CancellationToken ct)
    {
        if (hashes.Count == 0) return null;

        ProgressStatus = Loc.Get("DecorNpc.Progress.Uploading");
        ProgressPercent = 0.60f;
        var uploadProgress = new Progress<string>(status => ProgressStatus = status);
        var failed = await _fileUploadManager.UploadFiles(hashes, uploadProgress, ct).ConfigureAwait(false);
        if (failed.Count == 0) return null;

        int oversized = failed.Count(_fileUploadManager.IsOversizedUpload);
        _logger.LogWarning("Publication refusée : {Count} fichiers de mods de PNJ non envoyés, dont {Oversized} trop volumineux", failed.Count, oversized);
        return oversized > 0
            ? Loc.Get("HousingScenario.Error.OversizedFiles", oversized)
            : Loc.Get("DecorNpc.Error.UploadFailed", failed.Count);
    }

    private static NpcBuild RefuseNpcs(string error) => new(null, [], 0, 0, error);

    private static string DescribeNpcError(StageNpcBuildError error)
        => error switch
        {
            StageNpcBuildError.TooMany => Loc.Get("DecorNpc.Error.TooMany", StageNpcLimits.MaxPublished),
            StageNpcBuildError.TooManyActions => Loc.Get("DecorNpc.Error.TooManyActions", StageNpcLimits.MaxActions, StageNpcLimits.MaxPathPoints),
            StageNpcBuildError.TooManyFiles => Loc.Get("DecorNpc.Error.TooManyFiles", StageNpcLimits.MaxFiles),
            StageNpcBuildError.ModsTooLarge => Loc.Get("DecorNpc.Error.ModsTooLarge", StageNpcLimits.MaxModBytes >> 20),
            StageNpcBuildError.TooLarge => Loc.Get("DecorNpc.Error.TooLarge"),
            StageNpcBuildError.TooSpread => Loc.Get("DecorNpc.Error.TooSpread", StageNpcLimits.MaxDistance),
            _ => Loc.Get("DecorNpc.Error.InvalidPosition"),
        };

    private (string Hash, long Size)? ImportResource(StageDefinitionRewriter.ModResource resource)
    {
        string extension = ExtensionOf(resource.GamePath);
        try
        {
            switch (resource.Type)
            {
                case "Disk":
                {
                    string? existingMarker = StageDefinitionRewriter.ReadMarker(resource.Node);
                    if (existingMarker != null)
                    {
                        var cached = _fileCacheManager.GetFileCacheByHash(existingMarker);
                        return cached != null && File.Exists(cached.ResolvedFilepath) ? (existingMarker, new FileInfo(cached.ResolvedFilepath).Length) : null;
                    }

                    string? diskPath = resource.Node["SourceDiskPath"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath)) return null;

                    string? modDirectory = _penumbra.ModDirectory;
                    if (!string.IsNullOrEmpty(modDirectory)
                        && diskPath.StartsWith(modDirectory, StringComparison.OrdinalIgnoreCase)
                        && _fileCacheManager.GetFileCachesByPaths([diskPath]).TryGetValue(diskPath, out var entry)
                        && entry != null)
                    {
                        return (entry.Hash, new FileInfo(diskPath).Length);
                    }

                    return ImportFileIntoCache(diskPath, extension);
                }
                case "Embedded":
                {
                    string? base64 = resource.Node["CompressedDataBytes"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(base64)) return null;
                    byte[] compressed = Convert.FromBase64String(base64);
                    ModCompressionScheme scheme = ReadCompressionScheme(resource.Node["CompressionScheme"]);
                    byte[] bytes = EmbeddedModResourceDefinition.DecompressDataBytes(compressed, scheme);
                    return ImportBytesIntoCache(bytes, extension);
                }
                default:
                    return null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ressource de Stage ignorée ({type})", resource.Type);
            return null;
        }
    }

    private static ModCompressionScheme ReadCompressionScheme(JsonNode? node)
    {
        if (node == null) return ModCompressionScheme.None;
        if (node.GetValueKind() == System.Text.Json.JsonValueKind.Number)
            return (ModCompressionScheme)node.GetValue<int>();
        string? text = node.GetValue<string>();
        return Enum.TryParse(text, ignoreCase: true, out ModCompressionScheme scheme) ? scheme : ModCompressionScheme.None;
    }

    private (string Hash, long Size)? ImportFileIntoCache(string sourcePath, string extension)
    {
        string hash = sourcePath.GetFileHash();
        string target = _fileCacheManager.GetCacheFilePath(hash, extension);
        if (!File.Exists(target))
            File.Copy(sourcePath, target);
        return RegisterCacheFile(hash, target);
    }

    private (string Hash, long Size)? ImportBytesIntoCache(byte[] bytes, string extension)
    {
        string hash = Convert.ToHexString(SHA1.HashData(bytes));
        string target = _fileCacheManager.GetCacheFilePath(hash, extension);
        if (!File.Exists(target))
            File.WriteAllBytes(target, bytes);
        return RegisterCacheFile(hash, target);
    }

    private (string Hash, long Size)? RegisterCacheFile(string hash, string target)
    {
        var entry = _fileCacheManager.GetFileCacheByHash(hash) ?? _fileCacheManager.CreateCacheEntry(target, hash);
        if (entry == null) return null;
        return (hash, new FileInfo(target).Length);
    }

    private static string ExtensionOf(string gamePath)
    {
        int dot = gamePath.LastIndexOf('.');
        string extension = dot >= 0 && dot < gamePath.Length - 1 ? gamePath[(dot + 1)..] : "dat";
        return SafeExtensionPattern().IsMatch(extension) ? extension.ToLowerInvariant() : "dat";
    }

    private static bool IsSafeGamePath(string gamePath)
        => GamePathPolicy.IsSafeGamePath(gamePath);

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    [GeneratedRegex("^[a-zA-Z0-9]{1,8}$", RegexOptions.None, 100)]
    private static partial Regex SafeExtensionPattern();

    public Task UpdateVisibilityAsync(Guid shareId, string description, List<string> allowedIndividuals, List<string> allowedSyncshells)
    {
        return RunOperation(async () =>
        {
            var updated = await _apiController.StageShareUpdate(new StageShareUpdateRequestDto
            {
                ShareId = shareId,
                Description = Truncate(description, MaxDescriptionLength),
                AllowedIndividuals = allowedIndividuals,
                AllowedSyncshells = allowedSyncshells,
            }).ConfigureAwait(false);

            if (updated == null)
            {
                LastError = Loc.Get("Stages.Error.UpdateFailed");
                return;
            }

            await InternalRefreshAsync().ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("Stages.Success.Updated"), updated.StageName);
        });
    }

    public Task DeleteAsync(Guid shareId)
    {
        return RunOperation(async () =>
        {
            string? name = _ownShares.FirstOrDefault(s => s.Id == shareId)?.StageName;
            bool deleted = await _apiController.StageShareDelete(shareId).ConfigureAwait(false);
            if (!deleted)
            {
                if (await InternalRefreshAsync().ConfigureAwait(false) && !_ownShares.Any(s => s.Id == shareId)) LastSuccess = HubSuccess.For(Loc.Get("HousingScenario.Success.Refreshed"));
                else LastError = Loc.Get("Stages.Error.DeleteFailed");
                return;
            }

            EndSessionOf(shareId);
            _configService.Current.StageShareSourceFiles.Remove(shareId.ToString());
            RemoveLink(shareId, _apiController.AccountScope);
            _configService.Save();
            ShareAuthors.Forget(_configService, [shareId]);
            ForgetEdits(shareId);
            await InternalRefreshAsync().ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("Stages.Success.Deleted"), name);
        });
    }

    public void ClearError() => LastError = null;

    public async Task<bool> RefreshSilentlyAsync(bool announceRevoked = true)
    {
        await _operationSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            return !_disposed && await InternalRefreshAsync(announceRevoked).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lecture silencieuse des décors partagés en échec");
            return false;
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    public void ForgetShares(IReadOnlyCollection<Guid> shareIds)
    {
        if (shareIds.Count == 0) return;
        bool changed = false;
        foreach (Guid id in shareIds)
        {
            EndSessionOf(id);
            changed |= _configService.Current.StageShareSourceFiles.Remove(id.ToString());
            changed |= RemoveLink(id, _apiController.AccountScope);
            ForgetEdits(id);
        }
        if (changed) _configService.Save();
        ShareAuthors.Forget(_configService, shareIds);
    }

    private async Task<bool> InternalRefreshAsync(bool announceRevoked = true)
    {
        await RefreshDelegatedInternalAsync(announceRevoked).ConfigureAwait(false);
        var own = await _apiController.StageShareReadOwn().ConfigureAwait(false);
        if (own == null) return false;
        _ownShares = [.. own];
        var here = own.Where(s => s is { IsOwner: true } && s.Location == AppliedLocation).ToList();
        var removed = _appliedStages.Where(a => IsOwnHere(a) && !here.Exists(s => s.Id == a.ShareId)).ToList();
        _ownStagesHere = here;
        foreach (var applied in removed) await RemoveAppliedInternalAsync(applied).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RefreshAvailableAsync(StageLocationDto location, CancellationToken ct = default, bool keepsMessages = false)
    {
        long epoch = LocationEpoch;
        bool isSettled = false;
        await RunOperation(async () =>
        {
            try
            {
                isSettled = await RefreshAvailableInternalAsync(location, epoch, ct).ConfigureAwait(false);
            }
            finally
            {
                _mediator.Publish(new LocalSharesListedMessage(PlaceElement.Decor));
            }
        }, keepsMessages, isDisplay: true).ConfigureAwait(false);
        return isSettled;
    }

    private async Task<bool> RefreshAvailableInternalAsync(StageLocationDto location, long epoch, CancellationToken ct)
    {
        AppliedLocation = location;
        if (!_stagehand.APIAvailable)
        {
            _availableStages = [];
            _ownStagesHere = [];
            ForgetApplied();
            return true;
        }

        ProgressStatus = Loc.Get("Stages.Progress.Searching");
        ProgressPercent = 0.02f;

        var shares = await _apiController.StageShareReadForLocation(location).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var config = _configService.Current;
        if (shares == null)
        {
            _logger.LogDebug("Décors partagés du lieu illisibles, nouvelle lecture à venir");
            _availableStages = [.. _availableStages.Where(s => s.Location == location && !IsDisabledForOwner(config, s.OwnerUid))];
            _ownStagesHere = [.. _ownStagesHere.Where(s => s.Location == location)];
            foreach (var applied in _appliedStages.Where(a => a.Source == AppliedStageSource.Location && IsDisabledForOwner(config, a.OwnerUid)).ToList())
                await RemoveAppliedInternalAsync(applied).ConfigureAwait(false);
            return false;
        }

        _ownStagesHere = [.. shares.Where(s => s is { IsOwner: true } && s.Location == location)];
        Interlocked.Exchange(ref _ownReadEpoch, epoch);
        shares.RemoveAll(s => s == null
                              || s.Location != location
                              || s.IsOwner
                              || s.StageFormatVersion > SupportedFormatVersion
                              || IsDisabledForOwner(config, s.OwnerUid));
        _availableStages = shares;
        if (!ShowsSeveral && RememberedDecorAt(location) is { } preferred)
        {
            foreach (var share in shares.Where(s => s.Id != preferred)) _consent.Release(share.Id);
        }

        var wanted = new HashSet<Guid>(shares.Select(s => s.Id));
        foreach (var applied in _appliedStages.Where(a => a.Source == AppliedStageSource.Location && !wanted.Contains(a.ShareId) && !IsOwnHere(a)).ToList())
        {
            await RemoveAppliedInternalAsync(applied).ConfigureAwait(false);
        }

        await CoverHereAsync().ConfigureAwait(false);
        return await ShowAcceptedAsync(location, epoch, ct).ConfigureAwait(false);
    }

    private async Task<bool> ShowAcceptedAsync(StageLocationDto location, long epoch, CancellationToken ct)
    {
        var shares = _availableStages;
        bool hasApproach = !IsIndoor(location) && OutdoorAreas.HasApproach(location.TerritoryId) && !_dalamudUtil.IsInDuty;
        bool isSettled = true;
        foreach (var accepted in shares.Where(s => _consent.IsAccepted(s.Id, ModifiedUtcOf(s)) && (!hasApproach || _consent.IsReached(s.Id)))
                     .GroupBy(s => (s.OwnerUid, s.PlaceId)).Select(g => g.MaxBy(s => s.CreatedUtc)!).OrderByDescending(s => s.CreatedUtc).Take(MaxShown).ToList())
        {
            if (_covered.Contains(accepted.Id)) continue;
            if (_appliedStages.Any(a => a.Visible && !IsOwnHere(a)
                && (a.ShareId == accepted.Id ? a.MissingFiles == 0 && a.ModifiedUtc == ModifiedUtcOf(accepted) : !ShowsSeveral))) continue;
            using var showing = _consent.LinkLoad(accepted.Id, ct);
            isSettled &= await ShowInternalAsync(accepted.Id, epoch, showing.Token).ConfigureAwait(false);
        }
        return isSettled;
    }

    public bool IsOwnHere(AppliedStage applied)
        => applied.Source == AppliedStageSource.Location && _ownStagesHere.Any(s => s.Id == applied.ShareId);

    private string? FindSource(StageShareEntryDto share, Dictionary<string, string> visible)
    {
        string? known = GetSourceFile(share.Id);
        if (known != null && File.Exists(known))
            return !visible.ContainsKey(known) && FindLink(share.Id)?.OriginalPath is { } original && visible.ContainsKey(original) ? original : known;
        return visible.FirstOrDefault(v => string.Equals(v.Value, share.StageName, StringComparison.OrdinalIgnoreCase)).Key ?? known;
    }

    public async Task<bool> ShowOwnAsync(IReadOnlySet<Guid> shownPlaces, bool isEditorOpen, CancellationToken ct)
    {
        long epoch = LocationEpoch;
        var visible = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in await GetLocalStagesAsync().ConfigureAwait(false))
        {
            if (stage.IsVisible && ResolveLocalStagePath(stage) is { } path) visible[path] = stage.Name;
        }

        bool isChecked = false;
        await _operationSemaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || !_stagehand.APIAvailable || !IsCurrentEpoch(epoch) || Interlocked.Read(ref _ownReadEpoch) < Interlocked.Read(ref _leftEpoch)) return true;
            isChecked = true;

            await CoverAsync(visible.Keys, isEditorOpen).ConfigureAwait(false);
            bool isRestored = await RestoreUncoveredAsync(epoch, ct).ConfigureAwait(false);

            var own = _ownStagesHere;
            var choice = OwnDecorPolicy.Choose(own.Where(s => s.StageFormatVersion <= SupportedFormatVersion)
                .Select(s => new OwnDecor(s.Id, s.PlaceId, s.CreatedUtc, FindSource(s, visible))), shownPlaces, visible.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), isEditorOpen);
            _ownChoice = choice;

            foreach (var applied in _appliedStages.Where(a => IsOwnHere(a) && !choice.Shown.Contains(a.ShareId)).ToList())
                await RemoveAppliedInternalAsync(applied).ConfigureAwait(false);
            if (!ShowsSeveral && ShowsOthersDecor) return isRestored;

            bool isComplete = isRestored;
            foreach (var share in own.Where(s => choice.Shown.Contains(s.Id) && !_consent.IsDeclinedSince(s.Id, Interlocked.Read(ref _arrivedAt))))
            {
                ct.ThrowIfCancellationRequested();
                if (!IsCurrentEpoch(epoch)) return true;
                var applied = _appliedStages.FirstOrDefault(a => a.ShareId == share.Id);
                if (applied is not { Visible: true } && !HasRoomForOwn) continue;
                if (applied == null || applied.MissingFiles > 0 || applied.ModifiedUtc != ModifiedUtcOf(share)) await ApplyShareAsync(share, epoch, ct).ConfigureAwait(false);
                else if (!applied.Visible && await ShowAgainAsync(applied, epoch).ConfigureAwait(false))
                    _mediator.Publish(new StageAppliedMessage(applied.ShareId, applied.OwnerUid, applied.StageName));
                isComplete &= _appliedStages.Any(a => a.ShareId == share.Id && a is { Visible: true, MissingFiles: 0 } && a.ModifiedUtc == ModifiedUtcOf(share));
            }
            if (!isComplete) _ownError = LastError;
            else if (_ownError != null && string.Equals(LastError, _ownError, StringComparison.Ordinal)) LastError = _ownError = null;
            return isComplete;
        }
        finally
        {
            if (isChecked && !ct.IsCancellationRequested) Interlocked.Exchange(ref _ownCheckedEpoch, epoch);
            ProgressStatus = null;
            ProgressPercent = 0f;
            _operationSemaphore.Release();
        }
    }

    private static DateTime ModifiedUtcOf(StageShareEntryDto share) => share.UpdatedUtc ?? share.CreatedUtc;

    public async Task<bool> IsReadableAsync(Guid shareId, CancellationToken ct)
    {
        long epoch = LocationEpoch;
        return await ReadSilentlyAsync(async () => IsCurrentEpoch(epoch) && _availableStages.FirstOrDefault(s => s.Id == shareId) is { } share
            ? (await FetchAsync(share).ConfigureAwait(false)).Plaintext : null, ct).ConfigureAwait(false) != null;
    }

    public Task<IReadOnlyDictionary<string, long>?> MeasureAsync(Guid shareId, CancellationToken ct)
    {
        long epoch = LocationEpoch;
        return ReadSilentlyAsync(async () =>
        {
            if (!IsCurrentEpoch(epoch) || _availableStages.FirstOrDefault(s => s.Id == shareId) is not { } share) return null;
            var (plaintext, _) = await FetchAsync(share).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (plaintext == null) return null;

            var wanted = ModFilesOf(plaintext).Where(f => f.IsFile)
                .Select(f => new FileReplacementData { Hash = f.Hash, GamePaths = [f.GamePath] })
                .Concat(NpcFilesOf(plaintext))
                .DistinctBy(f => f.Hash, StringComparer.Ordinal).ToList();
            return await _fileSizes.MeasureMissingAsync($"StageSize_{shareId:N}", wanted, ct).ConfigureAwait(false);
        }, ct);
    }

    public Task<IReadOnlyList<Vector3>?> LocateAsync(Guid shareId, CancellationToken ct)
    {
        long epoch = LocationEpoch;
        return ReadSilentlyAsync<IReadOnlyList<Vector3>>(async () =>
        {
            if (!IsCurrentEpoch(epoch) || _availableStages.Concat(_ownStagesHere).FirstOrDefault(s => s.Id == shareId) is not { } share) return null;
            var (plaintext, error) = await FetchAsync(share).ConfigureAwait(false);
            if (plaintext != null) return StageSpots.Of(plaintext);
            return string.Equals(error, UnavailableError, StringComparison.Ordinal) ? null : [];
        }, ct);
    }

    private static List<StageShareModRef> ModFilesOf(StageSharePlaintextV1 plaintext)
        => [.. (plaintext.ModFiles ?? []).Where(f => f is { ModpackId: not null, Size: >= 0 and <= MaxModFileBytes } && IsSafeGamePath(f.GamePath)
            && (f.SourceGamePath is { } source ? IsSafeGamePath(source) : GamePathPolicy.IsFileHash(f.Hash))).Take(MaxFileCount)];

    private static IEnumerable<FileReplacementData> NpcFilesOf(StageSharePlaintextV1 plaintext)
        => plaintext.NpcBlock is { Length: > 0 } block && StageNpcCodec.Decode(block, Vector3.Zero, Quaternion.Identity, 1f) is { } npcs
            ? NpcSceneFileResolver.CollectFiles(npcs.Entries.Where(e => !e.IsOff)).Values
            : [];

    public async Task RefreshAvailableHereAsync()
    {
        if (!_apiController.IsConnected || !IsStagehandAvailable) return;
        try
        {
            var location = await GetLocationAsync().ConfigureAwait(false);
            if (location != null) await RefreshAvailableAsync(location.Value).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Recherche des décors partagés ici en échec");
        }
    }

    public static bool IsIndoor(StageLocationDto location) => PlaceKey.IsIndoor(location);

    public async Task ShowStageAsync(Guid shareId, CancellationToken ct = default)
    {
        long epoch = LocationEpoch;
        AgreeTo(shareId);
        using var showing = _consent.LinkLoad(shareId, ct);
        var token = showing.Token;
        await RunDisplayAsync(() => ShowInternalAsync(shareId, epoch, token), epoch, token).ConfigureAwait(false);
    }

    private async Task RunDisplayAsync(Func<Task<bool>> display, long epoch, CancellationToken ct)
    {
        bool isSettled = false;
        await RunOperation(async () => isSettled = await display().ConfigureAwait(false), isDisplay: true).ConfigureAwait(false);
        if (!isSettled && IsCurrentEpoch(epoch) && !ct.IsCancellationRequested) _mediator.Publish(new ShareUnsettledMessage(PlaceElement.Decor));
    }

    private void AgreeTo(Guid shareId)
    {
        _consent.Reach(shareId);
        List<Guid> others = [.. _availableStages.Select(s => s.Id), .. _appliedStages.Select(a => a.ShareId)];
        if (_availableStages.FirstOrDefault(s => s.Id == shareId) is { } share)
        {
            if (PlaceKey.From(share.Location) is { } place) _consent.AcceptStage(place.Area, shareId, ModifiedUtcOf(share), keepOthers: ShowsSeveral);
            else _consent.Accept(shareId, ModifiedUtcOf(share));
            if (RememberedDecorAt(share.Location) is { } remembered) others.Add(remembered);
        }
        else _consent.EndSilence(shareId);
        if (ShowsSeveral) return;
        foreach (var other in others.Where(id => id != shareId)) _consent.Release(other);
    }

    private Guid? RememberedDecorAt(StageLocationDto location) => IsIndoor(location) ? null : _consent.AcceptedDecorAt(location.TerritoryId);

    private async Task<bool> ShowInternalAsync(Guid shareId, long epoch, CancellationToken ct)
    {
        var entry = _availableStages.FirstOrDefault(s => s.Id == shareId);
        if (entry == null || !_stagehand.APIAvailable || !IsCurrentEpoch(epoch)) return true;
        if (_covered.Contains(shareId))
        {
            LastError = Loc.Get("Stages.Edit.Error.CopyShown");
            return true;
        }

        ct.ThrowIfCancellationRequested();
        _consent.Reach(shareId);
        await MakeRoomAsync(new ShownDecor(shareId, entry.OwnerUid, entry.PlaceId, FromCatalog: false, await SpotsBesideCatalogAsync(entry).ConfigureAwait(false))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!IsCurrentEpoch(epoch)) return true;

        var applied = _appliedStages.FirstOrDefault(a => a.ShareId == shareId);
        if (applied != null && applied.ModifiedUtc == ModifiedUtcOf(entry))
        {
            await ShowAgainAsync(applied, epoch).ConfigureAwait(false);
            if (applied.MissingFiles == 0) return true;
        }

        await ApplyShareAsync(entry, epoch, ct).ConfigureAwait(false);
        return !_appliedStages.Any(a => a.Visible && a.ShareId == shareId && a.MissingFiles > 0);
    }

    public async Task<(bool Shown, bool IsSettled, bool IsAnnounced)> ShowExternalAsync(AppliedStage target, StageSharePlaintextV1 plaintext, Vector3 translation, long epoch, CancellationToken ct = default)
    {
        var id = target.ShareId;
        bool shown = false, wasReached = true, isAnnounced = false;
        await RunOperation(async () =>
        {
            if (!_stagehand.APIAvailable)
            {
                LastError = Loc.Get("Stages.Error.StagehandMissing");
                return;
            }
            if (!IsCurrentEpoch(epoch)) return;
            ct.ThrowIfCancellationRequested();
            if (target.Territory > 0 && !_consent.IsDecorAccepted(target.Territory, id, target.ModifiedUtc)) return;

            AgreeTo(id);
            await MakeRoomAsync(Describe(target) with { Spots = StageSpots.Of(plaintext) }).ConfigureAwait(false);

            string contentHash = StageSharePayloadCodec.Fingerprint(plaintext);
            var applied = _appliedStages.FirstOrDefault(a => a.ShareId == id);
            if (applied != null && string.Equals(applied.ContentHash, contentHash, StringComparison.Ordinal))
            {
                TryCommitStages(stages => [.. stages.Select(a => a.ShareId == id ? a with { StageName = target.StageName, Title = target.Title } : a)]);
                shown = await ShowAgainAsync(applied, epoch).ConfigureAwait(false);
                if (applied.MissingFiles == 0) return;
            }

            try
            {
                shown |= await ApplyPlaintextAsync(target with { ContentHash = contentHash }, plaintext, translation, epoch, () => isAnnounced = true, ct).ConfigureAwait(false);
            }
            catch (FilesUnreachedException)
            {
                wasReached = false;
                throw;
            }
        }).ConfigureAwait(false);
        return (shown, shown || (wasReached && _stagehand.APIAvailable), isAnnounced);
    }

    public Task ShowAppliedAsync(Guid id)
    {
        long epoch = LocationEpoch;
        AgreeTo(id);
        if (_appliedStages.FirstOrDefault(a => a.ShareId == id) is { Territory: > 0 } kept) _consent.AcceptDecor(kept.Territory, id, kept.ModifiedUtc, keepOthers: ShowsSeveral);
        return RunDisplayAsync(async () =>
        {
            var applied = _appliedStages.FirstOrDefault(a => a.ShareId == id);
            if (applied == null || !_stagehand.APIAvailable || !IsCurrentEpoch(epoch)) return true;
            if (applied.Source == AppliedStageSource.Location && _availableStages.Any(s => s.Id == id))
                return await ShowInternalAsync(id, epoch, CancellationToken.None).ConfigureAwait(false);

            await MakeRoomAsync(Describe(applied)).ConfigureAwait(false);
            await ShowAgainAsync(applied, epoch).ConfigureAwait(false);
            return true;
        }, epoch, CancellationToken.None);
    }

    public Task ApplyShownLimitAsync()
    {
        if (ShowsSeveral) return Task.CompletedTask;
        return RunOperation(async () =>
        {
            var shown = _appliedStages.Where(a => a.Visible && !IsOwnHere(a)).ToList();
            if (shown.Count == 0) return;
            var position = await ReadPositionAsync().ConfigureAwait(false);
            var kept = DecorLimitPolicy.Nearest([.. shown.Select(Describe)], position);
            foreach (var id in _consent.AcceptedDecorsAt(AppliedLocation?.TerritoryId ?? 0).Where(id => id != kept.Id)) _consent.Release(id);
            AgreeTo(kept.Id);
            await MakeRoomAsync(kept).ConfigureAwait(false);
        });
    }

    private async Task<Vector3?> ReadPositionAsync()
        => await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false) is { } player ? player.Position : null;

    private static ShownDecor Describe(AppliedStage applied)
        => new(applied.ShareId, applied.OwnerUid, applied.PlaceId, applied.Source == AppliedStageSource.Catalog, applied.Spots);

    private async Task<IReadOnlyList<Vector3>> SpotsBesideCatalogAsync(StageShareEntryDto share)
    {
        if (!ShowsSeveral || !_appliedStages.Any(a => a is { Visible: true, Source: AppliedStageSource.Catalog } && string.Equals(a.OwnerUid, share.OwnerUid, StringComparison.Ordinal))) return [];
        var (plaintext, _) = await FetchAsync(share).ConfigureAwait(false);
        return plaintext == null ? [] : StageSpots.Of(plaintext);
    }

    private async Task MakeRoomAsync(ShownDecor incoming)
    {
        var shown = _appliedStages.Where(a => a.Visible).ToList();
        int limit = MaxShown;
        var position = limit > 1 && shown.Count > 0 ? await ReadPositionAsync().ConfigureAwait(false) : null;
        foreach (var id in DecorLimitPolicy.ToRemove([.. shown.Select(Describe)], incoming, limit, position))
        {
            var other = shown.First(a => a.ShareId == id);
            if (limit <= 1 || IsOwnHere(other))
            {
                await HideAppliedAsync(other).ConfigureAwait(false);
                continue;
            }

            _logger.LogDebug("Stage {ShareId} retiré pour laisser la place à {Incoming}", id, incoming.Id);
            await RemoveAppliedInternalAsync(other).ConfigureAwait(false);
            _consent.Release(id);
            Displaced?.Invoke(id);
        }
    }

    private async Task HideAppliedAsync(AppliedStage applied)
    {
        if (await _stagehand.SetTemporaryStageVisibleAsync(StageIdFor(applied), false).ConfigureAwait(false))
            TryCommitStages(stages => [.. stages.Select(a => a.ShareId == applied.ShareId ? a with { Visible = false } : a)]);
    }

    private async Task<bool> ShowAgainAsync(AppliedStage applied, long epoch)
    {
        if (!IsCurrentEpoch(epoch)) return false;

        string stageId = StageIdFor(applied);
        if (!await _stagehand.SetTemporaryStageVisibleAsync(stageId, true).ConfigureAwait(false))
        {
            LastError = Loc.Get("Stages.Error.ApplyFailed");
            return false;
        }

        if (TryCommitStages(stages => [.. stages.Select(a => a.ShareId == applied.ShareId ? a with { Visible = true, Epoch = epoch } : a)], epoch))
            return true;

        _logger.LogDebug("Stage {ShareId} masqué : le lieu a changé pendant l'affichage", applied.ShareId);
        await _stagehand.SetTemporaryStageVisibleAsync(stageId, false).ConfigureAwait(false);
        return false;
    }

    public Task HideAllAsync()
    {
        List<Guid> unwanted = [.. _appliedStages.Select(a => a.ShareId), .. _ownStagesHere.Select(s => s.Id), .. _availableStages.Where(s => _consent.IsAccepted(s.Id, ModifiedUtcOf(s))).Select(s => s.Id)];
        if (AppliedLocation is { } here && !IsIndoor(here)) unwanted.AddRange(_consent.AcceptedDecorsAt(here.TerritoryId));
        foreach (var id in unwanted) _consent.Decline(id);
        AbandonDisplays();
        return RemoveAllAppliedAsync("demande manuelle");
    }

    public Task HideStageAsync(Guid shareId)
    {
        _consent.Decline(shareId);
        return RunOperation(async () =>
        {
            var applied = _appliedStages.FirstOrDefault(a => a.ShareId == shareId);
            if (applied == null || !applied.Visible) return;
            await HideAppliedAsync(applied).ConfigureAwait(false);
        });
    }

    private static bool IsDisabledForOwner(UmbraConfig config, string ownerUid)
    {
        var pairOverride = config.PairSyncOverrides.TryGetValue(ownerUid, out var entry) ? entry : null;
        return pairOverride?.DisableStages ?? config.DefaultDisableStages;
    }

    private async Task ApplyShareAsync(StageShareEntryDto share, long epoch, CancellationToken ct)
    {
        ProgressStatus = Loc.Get("Stages.Progress.Downloading");
        ProgressPercent = 0.10f;

        var (plaintext, error) = await FetchAsync(share).ConfigureAwait(false);
        if (plaintext == null)
        {
            if (_apiController.IsConnected && string.Equals(error, UnavailableError, StringComparison.Ordinal)) _availableStages = [.. _availableStages.Where(s => s.Id != share.Id)];
            LastError = Loc.Get(error ?? UnreadableError);
            return;
        }

        float[] t = plaintext.Translation is { Length: 3 } ? plaintext.Translation : [0f, 0f, 0f];
        string stageName = string.IsNullOrWhiteSpace(plaintext.StageName) ? share.StageName : plaintext.StageName;
        var target = new AppliedStage(share.Id, share.OwnerUid, stageName, true, ModifiedUtc: ModifiedUtcOf(share))
        {
            PlaceId = share.PlaceId,
            SwitchKeys = PlaceKey.From(share.Location) is { } place ? VisitSwitches.KeysOf(place.Area, share.OwnerUid, share.PlaceId, share.Id) : [],
        };
        await ApplyPlaintextAsync(target, plaintext, new Vector3(t[0], t[1], t[2]), epoch, null, ct).ConfigureAwait(false);
    }

    private async Task<(StageSharePlaintextV1? Plaintext, string? Error)> FetchAsync(StageShareEntryDto share)
    {
        var modifiedUtc = ModifiedUtcOf(share);
        var cached = _contents.Find(share.Id, 0, modifiedUtc);
        if (cached == null)
        {
            var payload = await _apiController.StageShareDownload(share.Id).ConfigureAwait(false);
            if (payload == null || payload.CipherData == null || payload.Nonce == null || payload.Salt == null || payload.Tag == null)
            {
                _logger.LogWarning("Stage {ShareId} indisponible au téléchargement", share.Id);
                return (null, UnavailableError);
            }

            try
            {
                cached = _contents.Store(share.Id, 0, modifiedUtc, Decrypt(payload));
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                _logger.LogWarning(ex, "Déchiffrement du Stage {ShareId} impossible", share.Id);
                return (null, "Stages.Error.DecryptFailed");
            }
        }

        var plaintext = StageSharePayloadCodec.TryDecode(cached.Content);
        if (plaintext != null) return (plaintext, null);

        _logger.LogWarning("Contenu de Stage illisible pour {ShareId}", share.Id);
        return (null, UnreadableError);
    }

    private static byte[] Decrypt(StageSharePayloadDto payload)
    {
        byte[] key = ShareCryptoHelper.DeriveKey(payload.ShareId, payload.Salt);
        byte[] plaintext = new byte[payload.CipherData.Length];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(payload.Nonce, payload.CipherData, payload.Tag, plaintext);
        return plaintext;
    }

    private async Task<bool> ApplyPlaintextAsync(AppliedStage target, StageSharePlaintextV1 plaintext, Vector3 translation, long epoch, Action? announced, CancellationToken ct)
    {
        var stay = _downloads.Token;
        if (!IsCurrentEpoch(epoch))
        {
            _logger.LogDebug("Stage {ShareId} abandonné : le lieu a changé pendant le téléchargement", target.ShareId);
            return false;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(plaintext.DefinitionJson);
        }
        catch (System.Text.Json.JsonException ex)
        {
            _logger.LogWarning(ex, "Définition de Stage illisible pour {ShareId}", target.ShareId);
            LastError = Loc.Get(UnreadableError);
            return false;
        }
        if (root == null)
        {
            LastError = Loc.Get(UnreadableError);
            return false;
        }
        if (!StageDefinitionRewriter.IsReceivedDefinitionSafe(root, GamePathPolicy.IsUnrootedPath, GamePathPolicy.IsFileHash))
        {
            _logger.LogWarning("Définition de Stage refusée pour {ShareId} : chemin non conforme", target.ShareId);
            LastError = Loc.Get("Stages.Error.ApplyFailed");
            return false;
        }

        var mods = ModFilesOf(plaintext);
        bool isWithinLimit = mods.Sum(f => f.Size) <= MaxModBytes;
        var (resolved, missing) = FindFiles(isWithinLimit ? mods : []);
        bool isShown = _appliedStages.Any(a => a.Visible && IsSameContent(a, target));
        using var load = missing.Count > 0 && !isShown ? _loads.Stage.Begin(HousingLoadPhase.Fetching) : null;
        if (missing.Count > 0) isWithinLimit = await DownloadFilesAsync(target.ShareId, missing, resolved, load, stay, ct).ConfigureAwait(false);
        if (!isWithinLimit)
        {
            _logger.LogWarning("Stage {ShareId} : fichiers de mods ignorés, plus de {Max} Mio", target.ShareId, MaxModBytes >> 20);
            mods.RemoveAll(f => f.IsFile);
        }
        StageDefinitionRewriter.RestoreResources(root, mods);
        var (count, oversized, unresolved) = await Task.Run(() => StageDefinitionRewriter.ResolveMarkers(root, resolved.GetValueOrDefault, MaxModBytes, ct), ct).ConfigureAwait(false);
        if (oversized > 0)
            _logger.LogWarning("Stage {ShareId} : {Count} ressources retirées, mods au-delà de {Max} Mio", target.ShareId, oversized, MaxModBytes >> 20);
        if (unresolved.Count > 0)
            _logger.LogWarning("Stage {ShareId} : {Count} ressources non résolues retirées", target.ShareId, unresolved.Count);
        _logger.LogDebug("Stage {ShareId} : {Count} ressources résolues", target.ShareId, count);
        if (_appliedStages.FirstOrDefault(a => IsSameContent(a, target)) is { } incomplete && unresolved.Count >= incomplete.MissingFiles)
            return await ShowAgainAsync(incomplete, epoch).ConfigureAwait(false);

        if (_configService.Current.StageClampShadowRanges)
        {
            int adjusted = StageLightPolicy.ClampShadowRanges(root);
            if (adjusted > 0)
                _logger.LogInformation("Stage {ShareId} : portée d'ombre réduite sur {Count} lumières", target.ShareId, adjusted);
        }

        ProgressStatus = Loc.Get("Stages.Progress.Applying");
        ProgressPercent = 0.90f;
        load?.Enter(HousingLoadPhase.Placing);

        float[] r = plaintext.Rotation is { Length: 4 } ? plaintext.Rotation : [0f, 0f, 0f, 1f];
        Quaternion rotation = new(r[0], r[1], r[2], r[3]);
        float scale = plaintext.UniformScale <= 0f ? 1f : plaintext.UniformScale;
        string stageId = StageIdFor(target);
        if (!IsCurrentEpoch(epoch))
        {
            _logger.LogDebug("Stage {ShareId} abandonné : le lieu a changé pendant le chargement", target.ShareId);
            return false;
        }
        ct.ThrowIfCancellationRequested();

        string definition = await Task.Run(() => StageDefinitionRewriter.Serialize(root), ct).ConfigureAwait(false);
        if (!IsCurrentEpoch(epoch)) return false;
        bool created = await _stagehand.CreateOrUpdateTemporaryStageAsync(stageId, definition,
            translation, rotation, scale, "UmbraSync " + target.StageName).ConfigureAwait(false);
        if (!created)
        {
            LastError = Loc.Get("Stages.Error.ApplyFailed");
            return false;
        }

        if (IsCurrentEpoch(epoch))
            await _stagehand.SetTemporaryStageVisibleAsync(stageId, true).ConfigureAwait(false);

        var npcs = plaintext.NpcBlock is { Length: > 0 } block
            ? new ShownStageNpcs(target.ShareId, target.OwnerUid, target.StageName, target.Source, block, translation, rotation, scale) { SwitchKeys = target.SwitchKeys }
            : null;
        var shown = target with
        {
            Visible = true,
            Epoch = epoch,
            Npcs = npcs,
            Spots = StageSpots.Of(root, plaintext.NpcBlock, translation, rotation, scale),
            MissingFiles = unresolved.Count,
        };
        if (!TryCommitStages(stages => [.. stages.Where(a => a.ShareId != target.ShareId), shown], epoch))
        {
            _logger.LogDebug("Stage {ShareId} retiré : le lieu a changé pendant l'affichage", target.ShareId);
            await _stagehand.DestroyTemporaryStageAsync(stageId).ConfigureAwait(false);
            return false;
        }

        if (load != null)
        {
            load.Complete();
            announced?.Invoke();
        }
        _logger.LogInformation("Stage {ShareId} appliqué", target.ShareId);
        _mediator.Publish(new StageAppliedMessage(target.ShareId, target.OwnerUid, target.StageName));
        return true;
    }

    private static bool IsSameContent(AppliedStage applied, AppliedStage target)
        => applied.ShareId == target.ShareId && applied.ModifiedUtc == target.ModifiedUtc && string.Equals(applied.ContentHash, target.ContentHash, StringComparison.Ordinal);

    private (Dictionary<string, string> Resolved, List<FileReplacementData> Missing) FindFiles(List<StageShareModRef> files)
    {
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<FileReplacementData>();
        foreach (var file in files.Where(f => f.IsFile))
        {
            if (resolved.ContainsKey(file.Hash)) continue;
            var cached = _fileCacheManager.GetFileCacheByHash(file.Hash);
            if (cached != null && File.Exists(cached.ResolvedFilepath))
            {
                resolved[file.Hash] = cached.ResolvedFilepath;
                continue;
            }
            if (!missing.Exists(m => string.Equals(m.Hash, file.Hash, StringComparison.Ordinal)))
                missing.Add(new FileReplacementData { Hash = file.Hash, GamePaths = [GamePathPolicy.IsSafeFileGamePath(file.GamePath) ? file.GamePath : "stage/resource.dat"] });
        }

        return (resolved, missing);
    }

    private async Task<bool> DownloadFilesAsync(Guid shareId, List<FileReplacementData> missing, Dictionary<string, string> resolved,
        HousingLoadTracker.Operation? load, CancellationToken stay, CancellationToken ct)
    {
        ProgressStatus = string.Format(CultureInfo.CurrentCulture, Loc.Get("Stages.Progress.DownloadingFiles"), missing.Count);
        ProgressPercent = 0.30f;
        _fileDownloadManager ??= _fileDownloadManagerFactory.Create();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, stay, ct);
        string downloadId = $"Stage_{shareId:N}";
        try
        {
            var progress = new FileDownloadStatus { TotalFiles = missing.Count };
            load?.EnterDownload(progress);
            var transfers = await _fileDownloadManager.InitiateDownloadList(downloadId, missing, linkedCts.Token).ConfigureAwait(false);
            if (transfers.Sum(t => t.Total) > MaxModBytes)
            {
                _fileDownloadManager.ClearDownload();
                return false;
            }
            await _fileDownloadManager.DownloadFiles(downloadId, missing, linkedCts.Token, progress).ConfigureAwait(false);
        }
        catch (Exception ex) when (!stay.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new FilesUnreachedException(ex);
        }
        stay.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();

        foreach (var file in missing)
        {
            var cached = _fileCacheManager.GetFileCacheByHash(file.Hash);
            if (cached != null && File.Exists(cached.ResolvedFilepath))
                resolved[file.Hash] = cached.ResolvedFilepath;
            else
                _logger.LogWarning("Fichier {Hash} toujours manquant après téléchargement du Stage", file.Hash);
        }
        return true;
    }

    public Task RemoveAllAppliedAsync(string reason, bool leftBehindOnly = false)
    {
        return RunOperation(async () =>
        {
            List<AppliedStage> stages;
            lock (_stateLock)
            {
                stages = [.. _appliedStages.Where(a => !leftBehindOnly || a.Epoch < _leftEpoch)];
            }
            if (stages.Count == 0) return;

            _logger.LogDebug("Retrait des Stages appliqués : {Reason}", reason);
            foreach (var applied in stages)
            {
                await RemoveAppliedInternalAsync(applied).ConfigureAwait(false);
            }
        });
    }

    private async Task RemoveAppliedInternalAsync(AppliedStage applied)
    {
        await _stagehand.DestroyTemporaryStageAsync(StageIdFor(applied)).ConfigureAwait(false);
        TryCommitStages(stages => [.. stages.Where(a => a.ShareId != applied.ShareId)]);
        _mediator.Publish(new StageRemovedMessage(applied.ShareId));
    }

    public void ForgetApplied()
    {
        IReadOnlyList<AppliedStage> previous = [];
        TryCommitStages(stages =>
        {
            previous = stages;
            return [];
        });
        foreach (var applied in previous)
            _mediator.Publish(new StageRemovedMessage(applied.ShareId));
    }

    private static string StageIdFor(AppliedStage applied)
        => applied.Source == AppliedStageSource.Catalog
            ? $"{IpcCallerStagehand.TemporaryStageIdPrefix}Catalog_{applied.ShareId:N}"
            : $"{IpcCallerStagehand.TemporaryStageIdPrefix}{applied.ShareId:N}";

    private async Task<T?> ReadSilentlyAsync<T>(Func<Task<T?>> read, CancellationToken ct) where T : class
    {
        await _operationSemaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _disposed ? null : await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Lecture silencieuse d'un décor partagé en échec");
            return null;
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    private Task RunOperation(Func<Task> operation, bool keepsMessages = false, bool isDisplay = false)
    {
        async Task Wrapper()
        {
            await _operationSemaphore.WaitAsync().ConfigureAwait(false);
            string? initialError = null;
            try
            {
                if (_disposed) return;
                _syncedSession = null;
                if (!keepsMessages || (isDisplay && _displayError != null && string.Equals(LastError, _displayError, StringComparison.Ordinal))) LastError = null;
                if (LastError == null) _displayError = null;
                if (!keepsMessages) LastSuccess = null;
                initialError = LastError;
                ProgressStatus = null;
                ProgressPercent = 0f;
                await operation().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Opération de partage de Stage annulée");
            }
            catch (FilesUnreachedException ex)
            {
                _logger.LogWarning(ex, "Fichiers du Stage non reçus");
                LastError = Loc.Get("HousingShare.ServerRequired");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erreur pendant une opération de partage de Stage");
                LastError = Loc.Get("HousingScenario.Error.Unexpected");
            }
            finally
            {
                if (isDisplay && !string.Equals(LastError, initialError, StringComparison.Ordinal)) _displayError = LastError;
                if (_syncedSession is { HasFailed: true } failed && !string.Equals(LastError, initialError, StringComparison.Ordinal)) failed.Error = LastError;
                ProgressStatus = null;
                ProgressPercent = 0f;
                _operationSemaphore.Release();
            }
        }

        var task = Wrapper();
        _currentTask = task;
        return task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _downloads.Stop();
            _lifetime.Stop();
            _fileDownloadManager?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Dispose du gestionnaire de téléchargement des Stages en échec");
        }
        _fileDownloadManager = null;
    }
}
