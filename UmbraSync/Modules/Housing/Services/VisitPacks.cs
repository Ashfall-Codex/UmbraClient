namespace UmbraSync.Modules.Housing.Services;

public sealed record VisitShare(Guid Id, PlaceElement Element, string OwnerUid, DateTime CreatedUtc)
{
    public DateTime ModifiedUtc { get; init; }
    public PlaceKey Address { get; init; }
    public string OwnerAlias { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public Guid? PlaceId { get; init; }
    public string PlaceName { get; init; } = string.Empty;
    public string? Title { get; init; }

    public string PackKey => PackKeyOf(OwnerUid, PlaceId);
    public string ConsentKey => ConsentKeyOf(Address, OwnerUid, PlaceId);

    public static string ConsentKeyOf(PlaceKey address, string ownerUid, Guid? placeId) => address + "|" + PackKeyOf(ownerUid, placeId);

    private static string PackKeyOf(string ownerUid, Guid? placeId) => placeId is { } id ? ownerUid + ":" + id.ToString("N") : ownerUid;
}

public sealed class VisitPack(string key, string ownerUid)
{
    private IReadOnlyList<VisitShare>? _landmarks;

    internal Dictionary<PlaceElement, long> SeenAt { get; } = [];
    internal bool IsPlaced { get; set; }
    internal long PlacedAt { get; set; }

    public string Key { get; } = key;
    public string ConsentKey => Shares.Count == 0 ? Key : Shares[0].Address + "|" + Key;
    public string OwnerUid { get; } = ownerUid;
    public string OwnerAlias { get; internal set; } = string.Empty;
    public string Name { get; internal set; } = string.Empty;
    public IReadOnlyList<VisitShare> Shares { get; internal set; } = [];
    public IReadOnlyList<PlaceElement> Elements { get; internal set; } = [];
    public IReadOnlyList<VisitShare> Landmarks => _landmarks ?? Shares;

    public IReadOnlySet<string> GetConsentKeys() => Shares.Select(s => s.ConsentKey).Append(ConsentKey).ToHashSet(StringComparer.Ordinal);

    public VisitShare? Latest(PlaceElement element) => Shares.Where(s => s.Element == element).MaxBy(s => s.CreatedUtc);

    public IReadOnlyList<VisitShare> Listed(PlaceElement element)
        => [.. Shares.Where(s => s.Element == element).OrderByDescending(s => s.CreatedUtc)];

    public VisitPack Only(Func<VisitShare, bool> isKept, Func<VisitShare, bool>? isLandmark = null)
    {
        List<VisitShare> kept = [.. Shares.Where(isKept)];
        return new VisitPack(Key, OwnerUid)
        {
            OwnerAlias = OwnerAlias,
            Name = Name,
            Shares = kept,
            Elements = [.. kept.Select(s => s.Element).Distinct().Order()],
            _landmarks = isLandmark == null ? null : [.. Landmarks.Where(isLandmark)],
        };
    }
}

public sealed class VisitPacks
{
    public const long ForgetDelayMs = 15_000;

    private readonly Dictionary<string, VisitPack> _packs = new(StringComparer.Ordinal);

    public IReadOnlyList<VisitPack> All { get; private set; } = [];

    public VisitPack? Find(string key) => _packs.GetValueOrDefault(key);

    public void Clear()
    {
        _packs.Clear();
        All = [];
    }

    public void Update(IEnumerable<VisitShare> shares, long now)
    {
        var offered = Gather(shares, now);
        foreach (var (key, content) in offered)
        {
            if (!_packs.TryGetValue(key, out var pack)) _packs[key] = pack = new VisitPack(key, content[0].OwnerUid);
            foreach (var share in content)
            {
                pack.SeenAt[share.Element] = now;
                if (share.PlaceId == null) continue;
                pack.IsPlaced = true;
                pack.PlacedAt = now;
            }
            pack.OwnerAlias = FirstText(content.Select(s => s.OwnerAlias)) ?? pack.OwnerAlias;
            pack.Name = NameOf(content) ?? (pack.Name.Length > 0 ? pack.Name : FirstText(content.OrderBy(s => s.Element).Select(s => s.Description)) ?? string.Empty);
        }

        foreach (var pack in _packs.Values.ToList())
        {
            pack.Shares = offered.TryGetValue(pack.Key, out var content) ? [.. content.OrderBy(s => s.Element).ThenByDescending(s => s.CreatedUtc)] : [];
            foreach (var element in pack.SeenAt.Where(seen => now - seen.Value >= ForgetDelayMs).Select(seen => seen.Key).ToList()) pack.SeenAt.Remove(element);
            pack.Elements = [.. pack.SeenAt.Keys.Order()];
            if (pack.Elements.Count == 0) _packs.Remove(pack.Key);
        }

        All = [.. _packs.Values.OrderBy(p => p.OwnerUid, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Key, StringComparer.Ordinal)];
    }

    private Dictionary<string, List<VisitShare>> Gather(IEnumerable<VisitShare> shares, long now)
    {
        var offered = shares.GroupBy(s => s.PackKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (string uid in offered.Values.Where(c => c[0].PlaceId == null).Select(c => c[0].OwnerUid).ToList())
        {
            if (SinglePlaceOf(uid, offered, now) is not { } place) continue;
            if (offered.TryGetValue(place, out var content)) content.AddRange(offered[uid]);
            else offered[place] = offered[uid];
            offered.Remove(uid);
            _packs.Remove(uid);
        }
        return offered;
    }

    private string? SinglePlaceOf(string uid, Dictionary<string, List<VisitShare>> offered, long now)
    {
        var places = offered.Where(o => o.Value[0].PlaceId != null && string.Equals(o.Value[0].OwnerUid, uid, StringComparison.Ordinal)).Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        places.UnionWith(_packs.Values.Where(p => p.IsPlaced && now - p.PlacedAt < ForgetDelayMs && string.Equals(p.OwnerUid, uid, StringComparison.Ordinal)).Select(p => p.Key));
        return places.Count == 1 ? places.First() : null;
    }

    private static string? NameOf(List<VisitShare> content) => FirstText(content.Select(s => s.PlaceName));

    private static string? FirstText(IEnumerable<string> texts) => texts.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))?.Trim();
}
