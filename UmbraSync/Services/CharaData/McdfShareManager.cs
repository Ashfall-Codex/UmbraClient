using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using UmbraSync.MareConfiguration;
using UmbraSync.API.Dto.McdfShare;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services.CharaData.Models;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Notification;

namespace UmbraSync.Services.CharaData;

public sealed partial class McdfShareManager(ILogger<McdfShareManager> logger, ApiController apiController,
    CharaDataFileHandler fileHandler, CharaDataManager charaDataManager,
    MareMediator mediator, NotificationTracker notificationTracker, ReceivedShareLedger shareLedger, ShareKeyring keyring, UmbraConfigService configService) : IMediatorSubscriber
{
    private readonly ILogger<McdfShareManager> _logger = logger;
    private readonly ApiController _apiController = apiController;
    private readonly CharaDataFileHandler _fileHandler = fileHandler;
    private readonly CharaDataManager _charaDataManager = charaDataManager;
    private readonly NotificationTracker _notificationTracker = notificationTracker;
    private readonly ReceivedShareLedger _shareLedger = shareLedger;
    private readonly ShareKeyring _keyring = keyring;
    private readonly UmbraConfigService _configService = configService;
    public MareMediator Mediator { get; } = mediator;
    // Au-delà de 90 MiB l'envoi passe par le streaming du hub ; le serveur refuse au-delà de McdfMaxSizeInMiB (2048 par défaut)
    private const int MaxUploadBytes = 2000 * 1024 * 1024;
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private volatile List<McdfShareEntryDto> _ownShares = [];
    private volatile List<McdfShareEntryDto> _sharedWithMe = [];
    private Task? _currentTask;
    private McdfTransferState? _transfer;
    private bool _initialRefreshDone;
    private string _scope = string.Empty;
    private readonly ConcurrentQueue<McdfShareReceivedMessage> _shareNotices = new();
    private CancellationTokenSource? _pollCts;

    private bool _mediatorSubscribed;

    public void EnsureSubscribed()
    {
        if (_mediatorSubscribed) return;
        _mediatorSubscribed = true;
        Mediator.Subscribe<McdfShareReceivedMessage>(this, (msg) =>
        {
            _shareNotices.Enqueue(msg);
            _ = RefreshAsync(CancellationToken.None);
        });
    }

    public void StartBackgroundPolling()
    {
        EnsureSubscribed();
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = new CancellationTokenSource();
        _ = BackgroundPollLoop(_pollCts.Token);
    }

    public void StopBackgroundPolling()
    {
        ResetKeySession();
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
    }

    private async Task BackgroundPollLoop(CancellationToken token)
    {
        // Initial refresh after short delay
        await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);

        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!IsBusy)
                {
                    await RunOperation(() => InternalRefreshAsync(token)).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background MCDF share poll failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(2), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public IReadOnlyList<McdfShareEntryDto> OwnShares => _ownShares;
    public IReadOnlyList<McdfShareEntryDto> SharedShares => _sharedWithMe;
    public bool IsBusy => _currentTask is { IsCompleted: false };
    public string? LastError { get; private set; }
    public string? LastSuccess { get; private set; }
    public McdfTransferState? Transfer => Volatile.Read(ref _transfer);

    public void DismissCompletedTransfer()
    {
        var transfer = Transfer;
        if (transfer is { Step: McdfTransferStep.Completed }) Interlocked.CompareExchange(ref _transfer, null, transfer);
    }

    private Task RunTransfer(McdfTransferKind kind, string name, Func<Task> operation)
    {
        var preparing = new McdfTransferState(kind, McdfTransferStep.Preparing, name);
        Interlocked.CompareExchange(ref _transfer, preparing, null);
        return RunOperation(async () =>
        {
            Volatile.Write(ref _transfer, preparing);
            bool succeeded = false;
            try
            {
                await operation().ConfigureAwait(false);
                succeeded = string.IsNullOrEmpty(LastError);
            }
            finally
            {
                Volatile.Write(ref _transfer, succeeded ? new McdfTransferState(kind, McdfTransferStep.Completed, name) : null);
            }
        });
    }

    private void ReportTransfer(McdfTransferStep step, long transferred = 0, long total = 0)
    {
        if (Transfer is { } transfer) Volatile.Write(ref _transfer, transfer with { Step = step, Transferred = transferred, Total = total });
    }

    private string DescribeShare(Guid shareId)
    {
        var description = _ownShares.Concat(_sharedWithMe).FirstOrDefault(share => share.Id == shareId)?.Description;
        return string.IsNullOrWhiteSpace(description) ? shareId.ToString("D", CultureInfo.InvariantCulture) : description;
    }

    public Task RefreshAsync(CancellationToken token)
    {
        return RunOperation(async () =>
        {
            if (!await InternalRefreshAsync(token).ConfigureAwait(false)) LastError = Loc.Get("CharaDataHub.Library.Fetch.Failed");
        });
    }

    public Task CreateShareAsync(string description, IReadOnlyList<string> allowedIndividuals, IReadOnlyList<string> allowedSyncshells, DateTime? expiresAtUtc, CancellationToken token)
    {
        return RunTransfer(McdfTransferKind.Upload, description, async () =>
        {
            token.ThrowIfCancellationRequested();

            var mcdfBytes = await _fileHandler.CreateCharaFileBytesAsync(description, UfcQuality.Standard,
                state => ReportTransfer(McdfTransferStep.Preparing, state.Done, state.Total), token).ConfigureAwait(false);
            if (mcdfBytes == null || mcdfBytes.Length == 0)
            {
                LastError = Loc.Get("CharaDataHub.Mcdf.Upload.PrepareFailed");
                return;
            }

            await UploadShareAsync(mcdfBytes,
                new ShareRequest(description, allowedIndividuals, allowedSyncshells, expiresAtUtc, null),
                "capture", token).ConfigureAwait(false);
        });
    }

    public Task GenerateFileAsync(string description, string filePath, UfcQuality quality, CancellationToken token)
    {
        return RunTransfer(McdfTransferKind.Generate, Path.GetFileName(filePath), async () =>
        {
            if (!await _fileHandler.SaveCharaFileAsync(description, filePath, quality,
                state => ReportTransfer(state.Total > 0 ? McdfTransferStep.Preparing : McdfTransferStep.Finishing, state.Done, state.Total), token).ConfigureAwait(false))
                LastError = Loc.Get("CharaDataHub.Ufc.Failed");
        });
    }

    public bool HasLoadedShares => _initialRefreshDone;

    public McdfShareEntryDto? FindOwnShare(string name)
        => string.IsNullOrWhiteSpace(name) ? null : _ownShares.FirstOrDefault(s => string.Equals((s.Description ?? string.Empty).Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    public Task CreateShareFromFileAsync(string description, string filePath, CancellationToken token)
        => CreateShareFromFileAsync(description, filePath, [], [], null, null, token);

    public Task CreateShareFromFileAsync(string description, string filePath, IReadOnlyList<string> allowedIndividuals, IReadOnlyList<string> allowedSyncshells, DateTime? expiresAtUtc, bool? allowDownload, CancellationToken token)
    {
        return RunTransfer(McdfTransferKind.Upload, description, async () =>
        {
            token.ThrowIfCancellationRequested();

            if (!File.Exists(filePath))
            {
                LastError = Loc.Get("CharaDataHub.Mcdf.Upload.FileNotFound");
                return;
            }

            var mcdfBytes = await File.ReadAllBytesAsync(filePath, token).ConfigureAwait(false);
            if (mcdfBytes.Length == 0)
            {
                LastError = Loc.Get("CharaDataHub.Mcdf.Upload.EmptyFile");
                return;
            }

            await UploadShareAsync(mcdfBytes,
                new ShareRequest(description, allowedIndividuals, allowedSyncshells, expiresAtUtc, allowDownload),
                "fichier", token).ConfigureAwait(false);
        });
    }

    private sealed record ShareRequest(string Description, IReadOnlyList<string> AllowedIndividuals,
        IReadOnlyList<string> AllowedSyncshells, DateTime? ExpiresAtUtc, bool? AllowDownload);
    
    private async Task UploadShareAsync(byte[] mcdfBytes, ShareRequest request, string origin, CancellationToken token)
    {
        if (mcdfBytes.Length > MaxUploadBytes)
        {
            LastError = string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Upload.TooLarge"),
                mcdfBytes.Length / (1024 * 1024), MaxUploadBytes / (1024 * 1024));
            _logger.LogWarning("MCDF upload refused: {Size} bytes exceeds the {Limit} bytes limit", mcdfBytes.Length, MaxUploadBytes);
            return;
        }

        if (!_apiController.IsConnected)
        {
            LastError = Loc.Get("CharaDataHub.Mcdf.Upload.NotConnected");
            return;
        }

        EnterScope(_apiController.AccountScope);
        if (!HasLoadedShares && !await InternalRefreshAsync(token).ConfigureAwait(false))
        {
            LastError = Loc.Get("CharaDataHub.Library.Fetch.Failed");
            return;
        }

        var existing = FindOwnShare(request.Description);
        var shareId = existing?.Id ?? Guid.NewGuid();

        // Remplacement : sans destinataires explicites, on conserve ceux du partage existant (le serveur reconstruit les listes depuis le DTO)
        var individuals = request.AllowedIndividuals;
        var syncshells = request.AllowedSyncshells;
        var expiresAtUtc = request.ExpiresAtUtc;
        if (existing != null && individuals.Count == 0 && syncshells.Count == 0)
        {
            individuals = existing.AllowedIndividuals;
            syncshells = existing.AllowedSyncshells;
            expiresAtUtc ??= existing.ExpiresAtUtc;
        }

        var prepared = _configService.Current.EncryptMcdfShares || McdfDownloadPolicy.KeepsEncryption(existing, request.AllowDownload)
            ? await PrepareEndToEndAsync(shareId, mcdfBytes, individuals, syncshells, token).ConfigureAwait(false)
            : PrepareLegacy(shareId, mcdfBytes);
        if (prepared == null) return;

        var uploadDto = prepared.Request;
        uploadDto.ShareId = shareId;
        uploadDto.Description = request.Description;
        uploadDto.ExpiresAtUtc = expiresAtUtc;
        uploadDto.AllowedIndividuals = individuals.ToList();
        uploadDto.AllowedSyncshells = syncshells.ToList();
        uploadDto.DownloadBlocked = uploadDto.Format == McdfShareFormats.EndToEnd
            && McdfDownloadPolicy.IsBlockedAfterUpload(existing, request.AllowDownload);

        long total = uploadDto.CipherData.Length;
        ReportTransfer(McdfTransferStep.Transferring, 0, total);
        bool accepted = await _apiController.McdfShareUpload(uploadDto,
            sent => ReportTransfer(sent < total ? McdfTransferStep.Transferring : McdfTransferStep.Finishing, sent, total)).ConfigureAwait(false);
        if (!accepted)
        {
            LastError = Loc.Get("CharaDataHub.Mcdf.Upload.Rejected");
            return;
        }

        await InternalRefreshAsync(token).ConfigureAwait(false);

        bool isShared = uploadDto.AllowedIndividuals.Count > 0 || uploadDto.AllowedSyncshells.Count > 0;
        if (isShared)
        {
            LastSuccess = prepared.WithoutKey > 0
                ? string.Format(CultureInfo.CurrentCulture, Loc.Get("CharaDataHub.Mcdf.Encryption.SharedWithPending"), prepared.WithoutKey)
                : null;
            WarnIfDownloadBlockIgnored(uploadDto.DownloadBlocked, _ownShares.Find(s => s.Id == shareId));
            NotifyShareCreated(request.Description, uploadDto.AllowedIndividuals.Count, uploadDto.AllowedSyncshells.Count);
        }
        else
        {
            NotifySaved(request.Description);
        }

        _logger.LogInformation("MCDF share {ShareId} uploaded from {Origin} ({Individuals} UID / {Syncshells} syncshells)",
            shareId, origin, uploadDto.AllowedIndividuals.Count, uploadDto.AllowedSyncshells.Count);
    }

    public Task DeleteShareAsync(Guid shareId)
    {
        return RunOperation(async () =>
        {
            var result = await _apiController.McdfShareDelete(shareId).ConfigureAwait(false);
            if (!result)
            {
                LastError = Loc.Get("CharaDataHub.Mcdf.Delete.Error");
                return;
            }

            _ownShares = _ownShares.Where(s => s.Id != shareId).ToList();
            _sharedWithMe = _sharedWithMe.Where(s => s.Id != shareId).ToList();
            await InternalRefreshAsync(CancellationToken.None).ConfigureAwait(false);
            LastSuccess = Loc.Get("CharaDataHub.Mcdf.Delete.Success");
        });
    }

    public Task UpdateShareAsync(McdfShareUpdateRequestDto updateRequest)
    {
        return RunOperation(async () =>
        {
            updateRequest.Envelopes = await CreateEnvelopesForUpdateAsync(updateRequest, CancellationToken.None).ConfigureAwait(false);
            var updated = await _apiController.McdfShareUpdate(updateRequest).ConfigureAwait(false);
            if (updated == null)
            {
                LastError = Loc.Get("CharaDataHub.Mcdf.Update.Error");
                return;
            }

            _ownShares = _ownShares.Select(s => s.Id == updated.Id ? updated : s).ToList();
            await SyncShareKeysAsync(CancellationToken.None).ConfigureAwait(false);
            LastSuccess = Loc.Get("CharaDataHub.Mcdf.Share.ShareSuccess");
            WarnIfDownloadBlockIgnored(updateRequest.DownloadBlocked == true, updated);
            NotifyShareUpdated(updateRequest.Description);
        });
    }

    private void WarnIfDownloadBlockIgnored(bool requested, McdfShareEntryDto? stored)
    {
        if (!requested || stored is not { DownloadBlocked: false }) return;
        LastSuccess = null;
        LastError = Loc.Get("CharaDataHub.Mcdf.Save.BlockIgnored");
    }

    public Task ApplyFileAsync(string name, string filePath)
    {
        return RunTransfer(McdfTransferKind.Apply, name, async () =>
        {
            ReportTransfer(McdfTransferStep.Finishing);
            await Task.Run(() => _charaDataManager.LoadMcdf(filePath)).ConfigureAwait(false);
            await ApplyLoadedAsync().ConfigureAwait(false);
        });
    }

    private async Task ApplyLoadedAsync()
    {
        try
        {
            if (!await _charaDataManager.McdfApplyToGposeTarget().ConfigureAwait(false))
                LastError = Loc.Get("CharaDataHub.Library.Transfer.Apply.Failed");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "MCDF could not be applied");
            LastError = Loc.Get("CharaDataHub.Library.Transfer.Apply.Failed");
        }
    }

    public Task ApplyShareAsync(Guid shareId, CancellationToken token)
    {
        return RunTransfer(McdfTransferKind.Apply, DescribeShare(shareId), async () =>
        {
            token.ThrowIfCancellationRequested();
            var plainBytes = await DownloadAndDecryptShareAsync(shareId, saving: false, token).ConfigureAwait(false);
            if (plainBytes == null)
            {
                LastError ??= "Échec du téléchargement du partage MCDF.";
                return;
            }

            var tempPath = await _charaDataManager.LoadMcdfFromBytes(plainBytes, token).ConfigureAwait(false);
            try
            {
                await ApplyLoadedAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // ignored
                }
            }
        });
    }

    public Task ExportShareAsync(Guid shareId, string filePath, CancellationToken token)
    {
        return RunTransfer(McdfTransferKind.Download, DescribeShare(shareId), async () =>
        {
            token.ThrowIfCancellationRequested();
            _logger.LogInformation("Downloading MCDF share {ShareId} to {FilePath}", shareId, filePath);
            var plainBytes = await DownloadAndDecryptShareAsync(shareId, saving: true, token).ConfigureAwait(false);
            if (plainBytes == null)
            {
                LastError ??= "Échec du téléchargement du partage MCDF.";
                _logger.LogWarning("Download failed for MCDF share {ShareId}: payload null or decryption error", shareId);
                return;
            }

            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllBytesAsync(filePath, plainBytes, token).ConfigureAwait(false);
            _logger.LogInformation("MCDF share {ShareId} saved to {FilePath} ({Bytes} bytes)", shareId, filePath, plainBytes.Length);
        });
    }

    public Task DownloadShareToFileAsync(McdfShareEntryDto entry, string filePath, CancellationToken token)
    {
        _logger.LogDebug("DownloadShareToFileAsync requested for share {ShareId}", entry.Id);
        return ExportShareAsync(entry.Id, filePath, token);
    }

    private async Task<byte[]?> DownloadAndDecryptShareAsync(Guid shareId, bool saving, CancellationToken token)
    {
        var payload = await _apiController.McdfShareDownload(shareId, token).ConfigureAwait(false);
        if (payload == null)
        {
            LastError = "Partage indisponible.";
            return null;
        }

        if (saving && !McdfDownloadPolicy.CanSave(payload.DownloadBlocked, IsSelf(payload.OwnerUid)))
        {
            LastError = Loc.Get("CharaDataHub.Mcdf.Save.Blocked");
            return null;
        }

        var cipherData = payload.CipherData;
        if (payload.CipherLength > cipherData.Length)
        {
            cipherData = await _apiController.McdfShareDownloadCipher(payload, token,
                received => ReportTransfer(McdfTransferStep.Transferring, received, payload.CipherLength)).ConfigureAwait(false);
            if (cipherData == null)
            {
                LastError = "Échec du téléchargement du partage MCDF.";
                return null;
            }
        }

        ReportTransfer(McdfTransferStep.Finishing);
        byte[]? key = GetPayloadKey(payload);
        if (key == null) return null;

        byte[] plaintext;
        try
        {
            var associatedData = payload.Format == McdfShareFormats.EndToEnd
                ? McdfShareCrypto.ContentAssociatedData(shareId, payload.OwnerUid)
                : null;
            plaintext = McdfShareCrypto.Decrypt(cipherData, payload.Nonce, payload.Tag, key, associatedData);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Failed to decrypt MCDF share {ShareId}", shareId);
            LastError = "Impossible de déchiffrer le partage MCDF.";
            return null;
        }

        token.ThrowIfCancellationRequested();
        return plaintext;
    }

    private async Task<bool> InternalRefreshAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = _apiController.AccountScope;
        var own = await _apiController.McdfShareGetOwn().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var shared = await _apiController.McdfShareGetShared().ConfigureAwait(false);
        if (own == null || shared == null) return false;
        if (scope.Length == 0 || !string.Equals(scope, _apiController.AccountScope, StringComparison.Ordinal)) return false;

        EnterScope(scope);
        AnnounceNewShares(scope, shared);

        _ownShares = own;
        _sharedWithMe = shared;
        await SyncShareKeysAsync(token).ConfigureAwait(false);
        _initialRefreshDone = true;
        return true;
    }

    private void EnterScope(string scope)
    {
        if (scope.Length == 0 || string.Equals(_scope, scope, StringComparison.Ordinal)) return;
        _scope = scope;
        _initialRefreshDone = false;
        _ownShares = [];
        _sharedWithMe = [];
        _ownKeys.Clear();
    }

    private async Task LeaveOtherScopeAsync(CancellationToken token)
    {
        await _operationSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            EnterScope(_apiController.AccountScope);
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    private void AnnounceNewShares(string scope, IReadOnlyList<McdfShareEntryDto> shared)
    {
        HashSet<Guid> justSent = [];
        while (_shareNotices.TryDequeue(out var notice))
        {
            var sent = shared
                .Where(s => string.Equals(s.OwnerUid, notice.OwnerUid, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.Description ?? string.Empty, notice.Description ?? string.Empty, StringComparison.Ordinal))
                .MaxBy(s => s.CreatedUtc);
            if (sent != null) justSent.Add(sent.Id);
        }

        var present = shared.DistinctBy(s => s.Id).ToDictionary(s => s.Id);
        _notificationTracker.Update(entry =>
        {
            if (entry.Category != NotificationCategory.McdfShare || !string.Equals(entry.Scope, scope, StringComparison.Ordinal)) return entry;
            return entry.Target is { } id && present.TryGetValue(id, out var share) ? entry.WithShare(share.Description, OwnerOf(share)) : null;
        });

        var fresh = _shareLedger.TakeNew(scope, [.. present.Keys], justSent);
        if (fresh.Count > 0) NotifySharesReceived(scope, fresh.Select(id => present[id]).ToList());
    }

    private static string OwnerOf(McdfShareEntryDto share) => string.IsNullOrWhiteSpace(share.OwnerAlias) ? share.OwnerUid : share.OwnerAlias;

    private Task RunOperation(Func<Task> operation)
    {
        async Task Wrapper()
        {
            await _operationSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                LastError = null;
                LastSuccess = null;
                await operation().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during MCDF share operation");
                LastError = ex.Message;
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

    private void NotifySaved(string description)
    {
        string safeDescription = string.IsNullOrWhiteSpace(description) ? "MCDF" : description;
        string toastTitle = Loc.Get("Notification.McdfSave.ToastTitle");
        string toastBody = string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.McdfSave.ToastBody"), safeDescription);
        Mediator.Publish(new DualNotificationMessage(toastTitle, toastBody, NotificationType.Success, TimeSpan.FromSeconds(4)));
    }

    private void NotifyShareCreated(string description, int individualCount, int syncshellCount)
    {
        string targetSummary = string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.McdfShare.Created.Summary"), individualCount, syncshellCount);
        string toastBody = string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.McdfShare.Created.ToastBody"), NameOf(description), targetSummary);
        Mediator.Publish(new DualNotificationMessage(Loc.Get("Notification.McdfShare.Created.ToastTitle"), toastBody, NotificationType.Success, TimeSpan.FromSeconds(4)));
    }

    private void NotifyShareUpdated(string description)
    {
        string toastBody = string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.McdfShare.Updated.ToastBody"), NameOf(description));
        Mediator.Publish(new DualNotificationMessage(Loc.Get("Notification.McdfShare.Updated.ToastTitle"), toastBody, NotificationType.Success, TimeSpan.FromSeconds(4)));
    }

    private void NotifySharesReceived(string scope, IReadOnlyList<McdfShareEntryDto> shares)
    {
        string toastTitle = Loc.Get(shares.Count == 1 ? "Notification.McdfShare.Received.ToastTitle" : "Notification.McdfShare.ReceivedMany.ToastTitle");
        string toastBody = shares.Count == 1
            ? string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.McdfShare.Received.ToastBody"), NameOf(shares[0].Description), OwnerOf(shares[0]))
            : string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.McdfShare.ReceivedMany.ToastBody"), shares.Count);

        Mediator.Publish(new DualNotificationMessage(toastTitle, toastBody, NotificationType.Info, TimeSpan.FromSeconds(4)));
        _notificationTracker.Upsert(shares.Select(share => NotificationEntry.McdfShareReceived(scope, share.Id, share.Description, OwnerOf(share))).ToList());
        _logger.LogInformation("MCDF shares received: {ShareIds}", string.Join(", ", shares.Select(share => share.Id)));
    }

    private static string NameOf(string? description) => string.IsNullOrWhiteSpace(description) ? Loc.Get("Notification.McdfShare.Unnamed") : description.Trim();
}
