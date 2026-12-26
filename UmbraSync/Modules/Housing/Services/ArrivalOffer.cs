using UmbraSync.API.Dto.DecorCatalog;

namespace UmbraSync.Modules.Housing.Services;

public sealed record ArrivalOffer(IReadOnlyList<ArrivalPack> Packs, IReadOnlyList<DecorCatalogEntryDto> Decors, bool Outdoor)
{
    public string OwnerName { get; init; } = string.Empty;
    public IReadOnlyList<Guid> Nearby { get; init; } = [];
    public long? Bytes { get; init; }

    public bool FromCatalog => Packs.Count == 0;
    public int Count => FromCatalog ? Decors.Count : Packs.Count;
    public bool IsSingle => Count == 1;
    public IEnumerable<string> Names => FromCatalog ? Decors.Select(d => PlaceTitleText.WithoutMark(d.Name)) : Packs.Select(p => p.Pack.Name);
    public IEnumerable<PlaceElement> Elements => Packs.SelectMany(p => p.Shares).Select(s => s.Element).Distinct().Order();
    public bool HasDecor => FromCatalog || Elements.Contains(PlaceElement.Decor);
    public IEnumerable<Guid> Ids => FromCatalog ? Decors.Select(d => d.Id) : Packs.SelectMany(p => p.Shares).Select(s => s.Id);
    public IEnumerable<Guid> NpcSources => FromCatalog ? Ids : Packs.SelectMany(p => p.Shares.Any(s => s.Element == PlaceElement.Npc) ? p.Pack.Shares : p.Shares).Select(s => s.Id);

    public bool HasSameContent(ArrivalOffer other) => Ids.ToHashSet().SetEquals(other.Ids);
}
