using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.Place;

namespace UmbraSync.WebAPI.SignalR;

public sealed partial class ApiController
{
    public bool PlacesUnsupported { get; private set; }

    public async Task<List<PlaceEntryDto>?> PlaceGetOwn()
    {
        if (!IsConnected) return null;
        try
        {
            var places = await _mareHub!.InvokeAsync<List<PlaceEntryDto>>(nameof(PlaceGetOwn), _connectionCancellationTokenSource.Token).ConfigureAwait(false);
            PlacesUnsupported = false;
            return places;
        }
        catch (Exception ex)
        {
            PlacesUnsupported = IsMissingHubMethod(ex);
            if (PlacesUnsupported) Logger.LogDebug(ex, "{method} indisponible sur ce serveur", nameof(PlaceGetOwn));
            else Logger.LogWarning(ex, "Error during {method}", nameof(PlaceGetOwn));
            return null;
        }
    }

    private static bool IsMissingHubMethod(Exception ex)
        => ex is HubException
            && (ex.Message.Contains("Method does not exist", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("Unknown hub method", StringComparison.OrdinalIgnoreCase));

    public async Task<PlaceEntryDto?> PlaceSave(PlaceSaveRequestDto dto)
    {
        if (!IsConnected) return null;
        try
        {
            return await _mareHub!.InvokeAsync<PlaceEntryDto?>(nameof(PlaceSave), dto, _connectionCancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(PlaceSave));
            return null;
        }
    }

    public async Task<bool> PlaceAttachShares(PlaceAttachRequestDto dto)
    {
        if (!IsConnected) return false;
        try
        {
            return await _mareHub!.InvokeAsync<bool>(nameof(PlaceAttachShares), dto, _connectionCancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(PlaceAttachShares));
            return false;
        }
    }

    public async Task<bool> PlaceDelete(Guid placeId)
    {
        if (!IsConnected) return false;
        try
        {
            return await _mareHub!.InvokeAsync<bool>(nameof(PlaceDelete), placeId, _connectionCancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during {method}", nameof(PlaceDelete));
            return false;
        }
    }

    public async Task<bool> PlaceLeaveEditing(Guid placeId)
    {
        if (!IsConnected) return false;
        try
        {
            return await _mareHub!.InvokeAsync<bool>(nameof(PlaceLeaveEditing), placeId, _connectionCancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bool isMissing = IsMissingHubMethod(ex);
            if (isMissing) CoEditingUnsupported = true;
            Logger.Log(isMissing ? LogLevel.Debug : LogLevel.Warning, ex, "{method} en échec", nameof(PlaceLeaveEditing));
            return false;
        }
    }
}
