namespace UmbraSync.Modules.Housing.Services;

public sealed record PublishedDecor(Guid ShareId, Guid? PlaceId, string Title, string? Path);

public sealed record LocalDecor(string Path, string Title, bool IsVisible, bool HasNpcsHere);

public sealed record NpcDecor(string Path, string Title, Guid? ShareId);

public static class NpcDecorPolicy
{
    public static IReadOnlyList<NpcDecor> Choose(Guid placeId, IEnumerable<PublishedDecor> publishedInArea, IEnumerable<LocalDecor> localDecorsHere)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chosen = new List<NpcDecor>();
        foreach (var decor in publishedInArea.Where(d => d.PlaceId != null).OrderByDescending(d => d.PlaceId == placeId))
        {
            if (decor.Path is not { Length: > 0 } path || !known.Add(path)) continue;
            if (decor.PlaceId == placeId) chosen.Add(new NpcDecor(path, decor.Title, decor.ShareId));
        }

        chosen.AddRange(localDecorsHere.Where(d => (d.IsVisible || d.HasNpcsHere) && known.Add(d.Path))
            .Select(d => new NpcDecor(d.Path, d.Title, null)));
        return chosen;
    }
}
