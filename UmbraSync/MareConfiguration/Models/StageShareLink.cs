namespace UmbraSync.MareConfiguration.Models;

public sealed record StageShareLink
{
    public Guid ShareId { get; init; }
    public string Scope { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string? OriginalPath { get; init; }
    public string FileHash { get; init; } = string.Empty;
    public string? NpcHash { get; init; }
    public string? LocalNpcHash { get; init; }
    public int? BaseRevision { get; init; }
    public bool IsDelegated { get; init; }
    public bool IsRetrieved { get; init; }
}
