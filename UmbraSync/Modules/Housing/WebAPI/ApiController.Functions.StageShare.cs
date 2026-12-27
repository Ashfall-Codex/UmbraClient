using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.StageShare;

namespace UmbraSync.WebAPI.SignalR;

public sealed partial class ApiController
{
    public async Task StageShareUpload(StageShareUploadRequestDto dto)
    {
        if (!IsConnected) return;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _connectionCancellationTokenSource.Token);
            await _mareHub!.InvokeAsync(nameof(StageShareUpload), dto, linkedCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(StageShareUpload));
            throw new InvalidOperationException($"Error during {nameof(StageShareUpload)}", ex);
        }
    }

    public bool CoEditingUnsupported { get; private set; }

    public async Task<StageSharePublishResultDto> StageSharePublish(StageShareUploadRequestDto dto)
        => await StageShareTryPublish(dto).ConfigureAwait(false) ?? throw new InvalidOperationException($"No answer from {nameof(StageSharePublish)}");

    public async Task<StageSharePublishResultDto?> StageShareTryPublish(StageShareUploadRequestDto dto)
    {
        if (!IsConnected) return null;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _connectionCancellationTokenSource.Token);
            var result = await _mareHub!.InvokeAsync<StageSharePublishResultDto?>(nameof(StageSharePublish), dto, linkedCts.Token).ConfigureAwait(false);
            CoEditingUnsupported = false;
            return result;
        }
        catch (Exception ex) when (IsMissingHubMethod(ex))
        {
            CoEditingUnsupported = true;
            Logger.LogDebug(ex, "{method} indisponible sur ce serveur", nameof(StageSharePublish));
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(StageSharePublish));
            throw new InvalidOperationException($"Error during {nameof(StageSharePublish)}", ex);
        }
    }

    public async Task<List<StageShareEntryDto>> StageShareGetDelegatedToMe() => await StageShareReadDelegatedToMe().ConfigureAwait(false) ?? [];

    public async Task<List<StageShareEntryDto>?> StageShareReadDelegatedToMe()
    {
        if (!IsConnected) return null;
        try
        {
            var shares = await _mareHub!.InvokeAsync<List<StageShareEntryDto>?>(nameof(StageShareGetDelegatedToMe), _connectionCancellationTokenSource.Token).ConfigureAwait(false);
            CoEditingUnsupported = false;
            return shares;
        }
        catch (Exception ex)
        {
            bool isMissing = IsMissingHubMethod(ex);
            if (isMissing) CoEditingUnsupported = true;
            Logger.Log(isMissing ? LogLevel.Debug : LogLevel.Warning, ex, "{method} en échec", nameof(StageShareGetDelegatedToMe));
            return null;
        }
    }

    public bool StageEditUnsupported { get; private set; }

    public async Task<StageEditSessionDto> StageEditJoin(Guid shareId) => await StageEditTryJoin(shareId).ConfigureAwait(false) ?? new StageEditSessionDto { ShareId = shareId };

    public async Task<StageEditSessionDto?> StageEditTryJoin(Guid shareId)
    {
        if (!IsConnected) return null;
        try
        {
            var session = await _mareHub!.InvokeAsync<StageEditSessionDto?>(nameof(StageEditJoin), shareId, _connectionCancellationTokenSource.Token).ConfigureAwait(false);
            StageEditUnsupported = false;
            return session;
        }
        catch (Exception ex)
        {
            StageEditUnsupported = IsMissingHubMethod(ex);
            Logger.Log(StageEditUnsupported ? LogLevel.Debug : LogLevel.Warning, ex, "{method} en échec", nameof(StageEditJoin));
            return null;
        }
    }

    public async Task StageEditLeave(Guid shareId)
    {
        if (!IsConnected) return;
        try
        {
            await _mareHub!.InvokeAsync(nameof(StageEditLeave), shareId, _connectionCancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{method} en échec", nameof(StageEditLeave));
        }
    }

    public async Task<StageSharePayloadDto?> StageShareDownload(Guid shareId)
    {
        if (!IsConnected) return null;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _connectionCancellationTokenSource.Token);
            return await _mareHub!.InvokeAsync<StageSharePayloadDto?>(nameof(StageShareDownload), shareId, linkedCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(StageShareDownload));
            throw new InvalidOperationException($"Error during {nameof(StageShareDownload)}", ex);
        }
    }

    public async Task<List<StageShareEntryDto>> StageShareGetOwn() => await StageShareReadOwn().ConfigureAwait(false) ?? [];

    public async Task<List<StageShareEntryDto>?> StageShareReadOwn()
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<List<StageShareEntryDto>>(nameof(StageShareGetOwn)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(StageShareGetOwn));
            return null;
        }
    }

    public async Task<List<StageShareEntryDto>> StageShareGetForLocation(StageLocationDto location) => await StageShareReadForLocation(location).ConfigureAwait(false) ?? [];

    public async Task<List<StageShareEntryDto>?> StageShareReadForLocation(StageLocationDto location)
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<List<StageShareEntryDto>>(nameof(StageShareGetForLocation), location).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(StageShareGetForLocation));
            return null;
        }
    }

    public async Task<StageShareEntryDto?> StageShareUpdate(StageShareUpdateRequestDto dto)
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<StageShareEntryDto?>(nameof(StageShareUpdate), dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(StageShareUpdate));
            throw new InvalidOperationException($"Error during {nameof(StageShareUpdate)}", ex);
        }
    }

    public async Task<bool> StageShareDelete(Guid shareId)
    {
        if (!IsConnected) return false;
        try
        {
            return await _mareHub!.InvokeAsync<bool>(nameof(StageShareDelete), shareId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(StageShareDelete));
            throw new InvalidOperationException($"Error during {nameof(StageShareDelete)}", ex);
        }
    }
}
