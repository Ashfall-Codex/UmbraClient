namespace UmbraSync.Modules.Housing.Services;

public sealed record HubSuccess(string Message, string Detail)
{
    public bool IsDisplay { get; init; }

    public static HubSuccess For(string message, params string?[] details)
        => new(message, string.Join(" · ", details.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!.Trim())));
}
