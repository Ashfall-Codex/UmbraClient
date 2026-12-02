using System.Net;
using System.Net.WebSockets;

namespace UmbraSync.WebAPI.SignalR;

public static class HubAuthRejection
{
    private const int MaxDepth = 8;

    public static bool IsUnauthorized(Exception? exception)
    {
        int depth = 0;
        for (Exception? current = exception; current != null && depth < MaxDepth; current = current.InnerException, depth++)
        {
            if (current is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }) return true;
            if (current is WebSocketException && current.Message.Contains("'401'", StringComparison.Ordinal)) return true;
            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(IsUnauthorized)) return true;
        }

        return false;
    }
}
