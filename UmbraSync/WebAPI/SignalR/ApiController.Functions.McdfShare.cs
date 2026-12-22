using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.McdfShare;

namespace UmbraSync.WebAPI.SignalR;

public sealed partial class ApiController
{
    private const int McdfStreamChunkSize = 1024 * 1024;
    private const int McdfInlineUploadLimit = McdfStreamChunkSize;
    private bool _mcdfDownloadInfoUnsupported;

    public async Task<List<McdfShareEntryDto>?> McdfShareGetOwn()
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<List<McdfShareEntryDto>>(nameof(McdfShareGetOwn)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareGetOwn));
            return null;
        }
    }

    public async Task<List<McdfShareEntryDto>?> McdfShareGetShared()
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<List<McdfShareEntryDto>>(nameof(McdfShareGetShared)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareGetShared));
            return null;
        }
    }

    public async Task<bool> McdfShareUpload(McdfShareUploadRequestDto requestDto, Action<long>? onProgress = null)
    {
        if (!IsConnected) return false;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _connectionCancellationTokenSource.Token);
            if (requestDto.CipherData.Length <= McdfInlineUploadLimit)
            {
                return await _mareHub!.InvokeAsync<bool>(nameof(McdfShareUpload), requestDto, linkedCts.Token).ConfigureAwait(false);
            }

            var header = new McdfShareUploadRequestDto
            {
                ShareId = requestDto.ShareId,
                Description = requestDto.Description,
                CipherData = [],
                Nonce = requestDto.Nonce,
                Salt = requestDto.Salt,
                Tag = requestDto.Tag,
                ExpiresAtUtc = requestDto.ExpiresAtUtc,
                AllowedIndividuals = requestDto.AllowedIndividuals,
                AllowedSyncshells = requestDto.AllowedSyncshells,
                Format = requestDto.Format,
                Envelopes = requestDto.Envelopes
            };
            return await _mareHub!.InvokeAsync<bool>("McdfShareUploadStream", header, McdfChunks(requestDto.CipherData, onProgress, linkedCts.Token), linkedCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareUpload));
            throw new InvalidOperationException($"Error during {nameof(McdfShareUpload)}", ex);
        }
    }

    public async Task<McdfSharePayloadDto?> McdfShareDownload(Guid shareId, CancellationToken token)
    {
        if (!IsConnected) return null;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _connectionCancellationTokenSource.Token, token);
            if (!_mcdfDownloadInfoUnsupported)
            {
                try
                {
                    return await _mareHub!.InvokeAsync<McdfSharePayloadDto?>("McdfShareDownloadInfo", shareId, linkedCts.Token).ConfigureAwait(false);
                }
                catch (HubException ex) when (IsUnknownHubMethod(ex))
                {
                    _mcdfDownloadInfoUnsupported = true;
                    Logger.LogDebug("McdfShareDownloadInfo absent du serveur, repli sur {method}", nameof(McdfShareDownload));
                }
            }
            return await _mareHub!.InvokeAsync<McdfSharePayloadDto?>(nameof(McdfShareDownload), shareId, linkedCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareDownload));
            throw new InvalidOperationException($"Error during {nameof(McdfShareDownload)}", ex);
        }
    }

    private static async IAsyncEnumerable<byte[]> McdfChunks(byte[] data, Action<long>? onProgress, [EnumeratorCancellation] CancellationToken token)
    {
        for (int offset = 0; offset < data.Length; offset += McdfStreamChunkSize)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(McdfStreamChunkSize, data.Length - offset);
            yield return data.AsSpan(offset, length).ToArray();
            onProgress?.Invoke(offset + (long)length);
            await Task.Yield();
        }
    }

    /// <summary>Récupère le chiffré d'un partage volumineux (payload.CipherLength &gt; payload.CipherData.Length).</summary>
    public async Task<byte[]?> McdfShareDownloadCipher(McdfSharePayloadDto payload, CancellationToken token, Action<long>? onProgress = null)
    {
        if (!IsConnected) return null;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _connectionCancellationTokenSource.Token, token);
            var cipher = new byte[payload.CipherLength];
            long received = 0;
            await foreach (var chunk in _mareHub!.StreamAsync<byte[]>("McdfShareDownloadStream", payload.ShareId, linkedCts.Token).ConfigureAwait(false))
            {
                if (received + chunk.Length > cipher.Length) return null;
                chunk.CopyTo(cipher, received);
                received += chunk.Length;
                onProgress?.Invoke(received);
            }
            return received == cipher.Length ? cipher : null;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareDownloadCipher));
            throw new InvalidOperationException($"Error during {nameof(McdfShareDownloadCipher)}", ex);
        }
    }

    public async Task<bool> McdfShareDelete(Guid shareId)
    {
        if (!IsConnected) return false;
        try
        {
            return await _mareHub!.InvokeAsync<bool>(nameof(McdfShareDelete), shareId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareDelete));
            throw new InvalidOperationException($"Error during {nameof(McdfShareDelete)}", ex);
        }
    }

    public async Task<McdfShareEntryDto?> McdfShareUpdate(McdfShareUpdateRequestDto requestDto)
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<McdfShareEntryDto?>(nameof(McdfShareUpdate), requestDto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareUpdate));
            throw new InvalidOperationException($"Error during {nameof(McdfShareUpdate)}", ex);
        }
    }

    public async Task<bool?> McdfShareKeyPublish(byte[] publicKey, CancellationToken token)
    {
        if (!IsConnected) return false;
        try
        {
            return await _mareHub!.InvokeAsync<bool>(nameof(McdfShareKeyPublish), publicKey, token).ConfigureAwait(false);
        }
        catch (HubException ex) when (IsUnknownHubMethod(ex))
        {
            Logger.LogDebug("{method} absent du serveur", nameof(McdfShareKeyPublish));
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareKeyPublish));
            return false;
        }
    }

    public async Task<List<McdfRecipientKeyDto>?> McdfShareGetRecipientKeys(McdfRecipientKeysRequestDto requestDto, CancellationToken token)
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<List<McdfRecipientKeyDto>?>(nameof(McdfShareGetRecipientKeys), requestDto, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareGetRecipientKeys));
            return null;
        }
    }

    public async Task<McdfShareKeyStateDto?> McdfShareGetKeyState(bool includeLegacy, CancellationToken token)
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<McdfShareKeyStateDto?>(nameof(McdfShareGetKeyState), includeLegacy, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareGetKeyState));
            return null;
        }
    }

    public async Task<bool> McdfShareAddEnvelopes(List<McdfShareEnvelopesRequestDto> requests, CancellationToken token)
    {
        if (!IsConnected) return false;
        try
        {
            return await _mareHub!.InvokeAsync<bool>(nameof(McdfShareAddEnvelopes), requests, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(McdfShareAddEnvelopes));
            return false;
        }
    }

    private static bool IsUnknownHubMethod(HubException ex)
        => ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("Unknown hub method", StringComparison.OrdinalIgnoreCase);
}
