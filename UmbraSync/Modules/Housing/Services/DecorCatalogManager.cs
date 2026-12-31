using Microsoft.Extensions.Logging;
using Stagehand.Api;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Dto.DecorCatalog;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.WebAPI.SignalR;

namespace UmbraSync.Modules.Housing.Services;

public sealed class DecorCatalogManager : IDisposable
{
    public const int PageSize = 24;
    private const int ZonePageSize = 50;
    private const int MaxPagesPerZone = 10;
    public const int MaxNameLength = 128;
    public const int MaxDescriptionLength = 1024;
    public const int MaxReasonLength = 500;
    private const int MaxContentBytes = 16 * 1024 * 1024;

    private readonly ILogger<DecorCatalogManager> _logger;
    private readonly ApiController _apiController;
    private readonly StageShareManager _stageShareManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly UmbraConfigService _configService;
    private readonly MareMediator _mediator;
    private readonly ProfileImageStore _previewStore;
    private readonly ConcurrentDictionary<Guid, Task> _previewTasks = new();
    private readonly ConcurrentDictionary<Guid, byte> _previewFailures = new();
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private IReadOnlyList<DecorCatalogEntryDto> _entries = [];
    private DecorAddress? _lastAddress;
    private Task? _currentTask;
    private bool _disposed;

    public DecorCatalogManager(ILogger<DecorCatalogManager> logger, ApiController apiController, StageShareManager stageShareManager,
        DalamudUtilService dalamudUtil, CacheFolders cacheFolders, UmbraConfigService configService, MareMediator mediator)
    {
        _logger = logger;
        _apiController = apiController;
        _stageShareManager = stageShareManager;
        _dalamudUtil = dalamudUtil;
        _configService = configService;
        _mediator = mediator;
        _previewStore = new ProfileImageStore(logger, cacheFolders.Previews);
    }

    public IReadOnlyList<DecorCatalogEntryDto> Entries => _entries;
    public int TotalCount { get; private set; }
    public int Page { get; private set; }
    public DecorCatalogListRequestDto LastRequest { get; private set; } = new() { PageSize = PageSize };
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
    public void ClearError() => LastError = null;
    public HubSuccess? LastSuccess { get; private set; }
    public bool IsStagehandAvailable => _stageShareManager.IsStagehandAvailable;

    public Task SearchAsync(DecorCatalogListRequestDto request, DecorAddress? address = null)
    {
        request.PageSize = PageSize;
        request.Page = Math.Max(0, request.Page);
        return RunOperation(async () =>
        {
            LastRequest = request;
            _lastAddress = address;
            if (!await ReadListAsync(request, address).ConfigureAwait(false)) LastError = Loc.Get("DecorCatalog.Error.ListFailed");
        });
    }

    private async Task<bool> ReadListAsync(DecorCatalogListRequestDto request, DecorAddress? address)
    {
        if (address is { IsResidential: true } ward)
        {
            var listed = await ListAllAsync(page => new DecorCatalogListRequestDto
            {
                SearchText = request.SearchText,
                Sort = request.Sort,
                OnlyMine = request.OnlyMine,
                OnlyFavorites = request.OnlyFavorites,
                Territory = ward.Territory,
                Page = page,
                PageSize = ZonePageSize,
            }, ward.Holds, CancellationToken.None).ConfigureAwait(false);
            if (listed == null) return false;

            List<DecorCatalogEntryDto> here = [.. listed.DistinctBy(e => e.Id)];
            _entries = [.. here.Skip(request.Page * PageSize).Take(PageSize)];
            TotalCount = here.Count;
            Page = request.Page;
            return true;
        }

        var response = await _apiController.DecorCatalogList(request).ConfigureAwait(false);
        if (response.TotalCount < 0) return false;
        KeepResponse(request, response);
        return true;
    }

    private void KeepResponse(DecorCatalogListRequestDto request, DecorCatalogListResponseDto response)
    {
        var entries = response.Entries ?? [];
        bool unfiltered = request.Territory > 0 && entries.Exists(e => e.Territory != request.Territory);
        _entries = unfiltered ? entries.FindAll(e => e.Territory == request.Territory) : entries;
        TotalCount = unfiltered ? _entries.Count : response.TotalCount;
        Page = response.Page;
    }

    public Task RefreshAsync() => SearchAsync(LastRequest, _lastAddress);

    public Task<IReadOnlyList<DecorCatalogEntryDto>?> ListAtAsync(uint territoryId, CancellationToken token)
        => ListAllAsync(page => new DecorCatalogListRequestDto { Territory = (int)territoryId, Sort = DecorCatalogSort.Popular, Page = page, PageSize = ZonePageSize },
            e => e.Territory == territoryId, token);

    public Task<IReadOnlyList<DecorCatalogEntryDto>?> ListMineAsync(CancellationToken token)
        => ListAllAsync(page => new DecorCatalogListRequestDto { OnlyMine = true, Page = page, PageSize = ZonePageSize }, e => e.IsOwner, token);

    private async Task<IReadOnlyList<DecorCatalogEntryDto>?> ListAllAsync(Func<int, DecorCatalogListRequestDto> requestOf, Predicate<DecorCatalogEntryDto> isWanted, CancellationToken token)
    {
        List<DecorCatalogEntryDto> found = [];
        for (int page = 0; page < MaxPagesPerZone; page++)
        {
            token.ThrowIfCancellationRequested();
            var response = await _apiController.DecorCatalogList(requestOf(page)).ConfigureAwait(false);
            if (response.TotalCount < 0) return null;

            var entries = response.Entries ?? [];
            found.AddRange(entries.Where(e => e != null && isWanted(e)));
            if (entries.Count == 0 || (page + 1) * ZonePageSize >= response.TotalCount) break;
        }
        return found;
    }

    public ProfileImage TryGetPreview(DecorCatalogEntryDto entry)
    {
        if (string.IsNullOrEmpty(entry.PreviewHash)) return ProfileImage.Empty;
        if (_previewStore.Contains(entry.PreviewHash)) return _previewStore.Get(entry.PreviewHash);
        if (_previewFailures.ContainsKey(entry.Id) || _disposed) return ProfileImage.Empty;

        _ = _previewTasks.GetOrAdd(entry.Id, id => Task.Run(async () =>
        {
            try
            {
                string? base64 = await _apiController.DecorCatalogGetPreview(id).ConfigureAwait(false);
                if (string.IsNullOrEmpty(base64) || _previewStore.Put(Convert.FromBase64String(base64)) == null)
                    _previewFailures[id] = 0;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Aperçu de décor {Id} indisponible", id);
                _previewFailures[id] = 0;
            }
            finally
            {
                _previewTasks.TryRemove(id, out _);
            }
        }));
        return ProfileImage.Empty;
    }

    public void ForgetPreview(DecorCatalogEntryDto entry) => _previewFailures.TryRemove(entry.Id, out _);

    public string? GetSourceFile(Guid id)
        => _configService.Current.DecorCatalogSourceFiles.TryGetValue(id.ToString(), out string? path) ? path : null;

    public Task PublishAsync(LocalStageDefinition stage, string name, string description, byte[]? preview, Guid? existingId = null,
        bool npcConsent = false, bool allowNpcLoss = false, string? acceptedProblem = null, CancellationToken ct = default)
    {
        return RunOperation(async () =>
        {
            try
            {
                await PublishInternalAsync(stage, name, description, preview, existingId, npcConsent, allowNpcLoss, acceptedProblem, ct).ConfigureAwait(false);
            }
            finally
            {
                _stageShareManager.ReportProgress(null, 0f);
            }
        });
    }

    private async Task PublishInternalAsync(LocalStageDefinition stage, string name, string description, byte[]? preview, Guid? existingId,
        bool npcConsent, bool allowNpcLoss, string? acceptedProblem, CancellationToken ct)
    {
        if (!IsStagehandAvailable)
        {
            LastError = Loc.Get("DecorCatalog.Error.StagehandMissing");
            return;
        }

        if (!npcConsent && _stageShareManager.HasLocalNpcs(stage))
        {
            LastError = Loc.Get("DecorNpc.Consent.Required");
            return;
        }

        var transform = await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false);
        if (transform == null)
        {
            LastError = Loc.Get("DecorCatalog.Error.PositionUnknown");
            return;
        }

        var location = await _stageShareManager.GetLocationAsync().ConfigureAwait(false);
        long startedAt = StageShareManager.EditTimestamp;
        var build = await _stageShareManager.BuildPlaintextAsync(stage, location, ct, acceptedProblem: acceptedProblem).ConfigureAwait(false);
        if (build.Plaintext == null || build.Path == null)
        {
            LastError = build.ErrorDetail ?? Loc.Get(build.ErrorKey ?? "Stages.Error.ParseFailed");
            if (build is { CanOverride: true, ErrorDetail: { } problem })
                PublishAnyway = () => PublishAsync(stage, name, description, preview, existingId, npcConsent: npcConsent, allowNpcLoss: allowNpcLoss, acceptedProblem: problem, ct: ct);
            return;
        }

        if (build.NpcCount > 0 && !npcConsent)
        {
            LastError = Loc.Get("DecorNpc.Consent.Required");
            return;
        }
        if (build.NpcCount == 0 && !allowNpcLoss && _entries.FirstOrDefault(e => e.Id == existingId) is { NpcCount: > 0 } published)
        {
            LastError = Loc.Get("DecorNpc.Republish.Loss", PlaceTitleText.WithoutMark(published.Name));
            return;
        }

        byte[] content = StageSharePayloadCodec.Encode(build.Plaintext);
        if (content.Length > MaxContentBytes)
        {
            LastError = Loc.Get("DecorCatalog.Error.TooLarge");
            return;
        }

        _stageShareManager.ReportProgress(Loc.Get("Stages.Progress.Publishing"), 0.80f);
        var mods = build.Plaintext.ModFiles.Where(f => f.IsFile).DistinctBy(f => f.Hash, StringComparer.Ordinal).ToList();
        string finalName = string.IsNullOrWhiteSpace(name) ? build.Plaintext.StageName : name.Trim();
        var anchor = StageSpots.CenterOf(StageSpots.Of(build.Plaintext)) ?? transform.Value.Position;
        var entry = await _apiController.DecorCatalogPublish(new DecorCatalogPublishRequestDto
        {
            Id = existingId ?? Guid.NewGuid(),
            Name = Truncate(finalName, MaxNameLength),
            Description = Truncate(description.Trim(), MaxDescriptionLength),
            PreviewImageBase64 = preview == null ? null : Convert.ToBase64String(preview),
            Content = content,
            AnchorX = anchor.X,
            AnchorY = anchor.Y,
            AnchorZ = anchor.Z,
            AnchorTerritory = location?.TerritoryId ?? 0,
            AnchorWorld = (int)(location?.WorldId ?? 0),
            AnchorWard = Math.Max(0, location?.WardId ?? 0),
            AnchorDivision = Math.Max(0, location?.DivisionId ?? 0),
            StageFormatVersion = build.Plaintext.StageFormatVersion,
            FileCount = mods.Count + build.NpcFileCount,
            TotalBytes = mods.Sum(f => f.Size) + build.NpcModBytes,
        }).ConfigureAwait(false);

        if (entry == null)
        {
            LastError = Loc.Get("DecorCatalog.Error.PublishRefused");
            return;
        }

        _configService.Current.DecorCatalogSourceFiles[entry.Id.ToString()] = build.Path;
        _configService.Save();
        _stageShareManager.MarkPublished(entry.Id, build.Path, startedAt);
        _previewFailures.TryRemove(entry.Id, out _);

        await ReloadInternalAsync().ConfigureAwait(false);
        string message = build.Skipped > 0
            ? string.Format(CultureInfo.CurrentCulture, Loc.Get("DecorCatalog.Success.PublishedSkipped"), build.Skipped)
            : Loc.Get("DecorCatalog.Success.Published");
        string npcs = StageShareManager.DescribePublishedNpcs(build);
        LastSuccess = HubSuccess.For(message, PlaceTitleText.WithoutMark(entry.Name), npcs);
        _mediator.Publish(new NotificationMessage(Loc.Get("DecorCatalog.Notification.Title"), message + npcs, StageShareManager.PublishedNotificationType(build)));
    }

    public Task UpdateAsync(Guid id, string name, string description, string? previewBase64)
    {
        return RunOperation(async () =>
        {
            var updated = await _apiController.DecorCatalogUpdate(new DecorCatalogUpdateRequestDto
            {
                Id = id,
                Name = Truncate(name.Trim(), MaxNameLength),
                Description = Truncate(description.Trim(), MaxDescriptionLength),
                PreviewImageBase64 = previewBase64,
            }).ConfigureAwait(false);

            if (updated == null)
            {
                LastError = Loc.Get("DecorCatalog.Error.UpdateFailed");
                return;
            }

            _previewFailures.TryRemove(id, out _);
            await ReloadInternalAsync().ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("DecorCatalog.Success.Updated"), PlaceTitleText.WithoutMark(updated.Name));
        });
    }

    public Task DeleteAsync(Guid id)
    {
        return RunOperation(async () =>
        {
            string? name = NameOf(id);
            bool deleted = await _apiController.DecorCatalogDelete(id).ConfigureAwait(false);
            if (!deleted)
            {
                LastError = Loc.Get("DecorCatalog.Error.DeleteFailed");
                return;
            }

            _configService.Current.DecorCatalogSourceFiles.Remove(id.ToString());
            _configService.Save();
            _stageShareManager.ForgetEdits(id);
            await ReloadInternalAsync().ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("DecorCatalog.Success.Deleted"), name);
        });
    }

    public Task SetFavoriteAsync(Guid id, bool favorite)
    {
        return RunOperation(async () =>
        {
            int total = await _apiController.DecorCatalogSetFavorite(id, favorite).ConfigureAwait(false);
            if (total < 0) return;
            var entry = _entries.FirstOrDefault(e => e.Id == id);
            if (entry == null) return;
            entry.IsFavorite = favorite;
            entry.FavoriteCount = total;
        });
    }

    public Task ReportAsync(Guid id, string reason)
    {
        return RunOperation(async () =>
        {
            await _apiController.DecorCatalogReport(new DecorCatalogReportDto { Id = id, Reason = Truncate(reason.Trim(), MaxReasonLength) }).ConfigureAwait(false);
            LastSuccess = HubSuccess.For(Loc.Get("DecorCatalog.Success.Reported"), NameOf(id));
        });
    }

    public async Task<bool> DisplayHereAsync(DecorCatalogEntryDto entry, bool remember = false, CancellationToken ct = default)
    {
        long epoch = _stageShareManager.LocationEpoch;
        bool isSettled = false;
        await RunOperation(async () =>
        {
            if (!IsStagehandAvailable)
            {
                LastError = Loc.Get("DecorCatalog.Error.StagehandMissing");
                return;
            }

            ct.ThrowIfCancellationRequested();
            (var payload, isSettled) = await DownloadAsync(entry.Id).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!isSettled)
            {
                LastError = Loc.Get("HousingShare.ServerRequired");
                return;
            }
            if (payload == null || payload.Content == null)
            {
                LastError = Loc.Get("DecorCatalog.Error.ContentUnreadable");
                return;
            }

            var plaintext = StageSharePayloadCodec.TryDecode(payload.Content);
            if (plaintext == null)
            {
                LastError = Loc.Get("DecorCatalog.Error.ContentUnreadable");
                return;
            }
            if (payload.StageFormatVersion > StageShareManager.SupportedFormatVersion)
            {
                LastError = Loc.Get("DecorCatalog.Error.FormatTooRecent");
                return;
            }

            float[] t = plaintext.Translation is { Length: 3 } ? plaintext.Translation : [0f, 0f, 0f];
            Vector3 translation = new(t[0], t[1], t[2]);
            string name = string.IsNullOrWhiteSpace(entry.Name) ? plaintext.StageName : PlaceTitleText.WithoutMark(entry.Name);
            var target = new StageShareManager.AppliedStage(entry.Id, entry.OwnerUid, name, true, StageShareManager.AppliedStageSource.Catalog,
                ModifiedUtc: ModifiedUtcOf(entry), Territory: remember ? entry.Territory : 0)
            {
                Title = PlaceTitleText.TitleOf(entry.Name),
            };
            (bool shown, isSettled, bool isAnnounced) = await _stageShareManager.ShowExternalAsync(target, plaintext, translation, epoch, ct).ConfigureAwait(false);

            if (!shown)
            {
                LastError = _stageShareManager.LastError;
                return;
            }

            if (!entry.IsOwner) entry.DisplayCount++;
            LastSuccess = HubSuccess.For(Loc.Get("DecorCatalog.Success.Displayed"), name) with { IsDisplay = isAnnounced };
        }).ConfigureAwait(false);
        return isSettled;
    }

    private async Task<(DecorCatalogPayloadDto? Payload, bool WasReached)> DownloadAsync(Guid id)
    {
        bool wasConnected = _apiController.IsConnected;
        try
        {
            var payload = await _apiController.DecorCatalogDownload(id).ConfigureAwait(false);
            return (payload, payload != null || (wasConnected && _apiController.IsConnected));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Décor {Id} : le serveur n'a pas répondu", id);
            return (null, false);
        }
    }

    public static DateTime ModifiedUtcOf(DecorCatalogEntryDto entry) => entry.UpdatedUtc ?? entry.CreatedUtc;

    private string? NameOf(Guid id) => _entries.FirstOrDefault(e => e.Id == id) is { } entry ? PlaceTitleText.WithoutMark(entry.Name) : null;

    private async Task ReloadInternalAsync()
    {
        await ReadListAsync(LastRequest, _lastAddress).ConfigureAwait(false);
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private Task RunOperation(Func<Task> operation)
    {
        async Task Wrapper()
        {
            await _operationSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;
                LastError = null;
                LastSuccess = null;
                await operation().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Opération du catalogue de décors annulée");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erreur pendant une opération du catalogue de décors");
                LastError = Loc.Get("HousingScenario.Error.Unexpected");
            }
            finally
            {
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
            _previewStore.Close();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Fermeture du cache d'aperçus de décors en échec");
        }
    }
}
