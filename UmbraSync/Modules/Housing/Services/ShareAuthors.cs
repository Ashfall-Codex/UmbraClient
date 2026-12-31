using UmbraSync.MareConfiguration;

namespace UmbraSync.Modules.Housing.Services;

public static class ShareAuthors
{
    public static string Of(UmbraConfigService config, Guid shareId) => config.Current.ShareAuthors.GetValueOrDefault(shareId.ToString(), string.Empty);

    public static void Remember(UmbraConfigService config, Guid shareId, string? character)
    {
        if (string.IsNullOrWhiteSpace(character)) return;
        config.Current.ShareAuthors = new(config.Current.ShareAuthors, StringComparer.Ordinal) { [shareId.ToString()] = character };
        config.Save();
    }

    public static void Forget(UmbraConfigService config, IReadOnlyCollection<Guid> shareIds)
    {
        var forgotten = shareIds.Select(id => id.ToString()).ToHashSet(StringComparer.Ordinal);
        var known = config.Current.ShareAuthors;
        if (!forgotten.Overlaps(known.Keys)) return;
        config.Current.ShareAuthors = known.Where(author => !forgotten.Contains(author.Key)).ToDictionary(StringComparer.Ordinal);
        config.Save();
    }
}
