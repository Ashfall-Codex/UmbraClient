namespace UmbraSync.Modules.Housing.Services;

public sealed record ArrivalOffer(IReadOnlyList<ArrivalPack> Packs, bool Outdoor)
{
    public string OwnerName { get; init; } = string.Empty;
    public IReadOnlyList<Guid> Nearby { get; init; } = [];
    public long? Bytes { get; init; }

    public int Count => Packs.Count;
    public bool IsSingle => Count == 1;
    public IEnumerable<string> Names => Packs.Select(p => p.Pack.Name);
    public IEnumerable<PlaceElement> Elements => Packs.SelectMany(p => p.Shares).Select(s => s.Element).Distinct().Order();
    public bool HasDecor => Elements.Contains(PlaceElement.Decor);
    public IEnumerable<Guid> Ids => Packs.SelectMany(p => p.Shares).Select(s => s.Id);
    public IEnumerable<Guid> NpcSources => Packs.SelectMany(p => p.Shares.Any(s => s.Element == PlaceElement.Npc) ? p.Pack.Shares : p.Shares).Select(s => s.Id);

    public bool HasSameContent(ArrivalOffer other) => Ids.ToHashSet().SetEquals(other.Ids);
}
