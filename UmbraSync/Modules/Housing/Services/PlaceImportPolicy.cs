using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.API.Dto.HousingShare;
using UmbraSync.API.Dto.Place;
using UmbraSync.API.Dto.StageShare;

namespace UmbraSync.Modules.Housing.Services;

public sealed record PlaceStrays(IReadOnlyList<HousingShareEntryDto> Furniture, IReadOnlyList<HousingNpcScenario> Scenes, IReadOnlyList<StageShareEntryDto> Decors)
{
    public static readonly PlaceStrays None = new([], [], []);
    public IReadOnlyList<HousingScenarioEntryDto> Scenarios { get; init; } = [];
    public bool IsEmpty => Furniture.Count == 0 && Scenes.Count == 0 && Decors.Count == 0 && Scenarios.Count == 0;
}

public static class PlaceImportPolicy
{
    private const int StoredNameLength = 64;
    public const int MaxNameLength = StoredNameLength - PlaceTitleText.MaxMarkLength;

    public static bool SharesArea(PlaceKey? left, PlaceKey? right) => left?.Area == right?.Area;

    public static List<PlaceEntryDto> PlacesAt(IEnumerable<PlaceEntryDto> places, PlaceKey key)
        => places.Where(p => PlaceKey.From(p) == key).ToList();

    public static List<PlaceEntryDto> PlacesSharing(IEnumerable<PlaceEntryDto> places, PlaceKey key)
        => places.Where(p => p.Kind == key.Kind && PlaceKey.From(p)?.Area == key.Area).ToList();

    public static PlaceEntryDto? PlaceForScene(IEnumerable<PlaceEntryDto> places, PlaceKey key)
        => PlacesSharing(places, key)
            .OrderByDescending(p => p.IsActive)
            .ThenByDescending(p => PlaceKey.From(p) == key)
            .FirstOrDefault();

    public static List<string> MergeEditors(IEnumerable<string> current, IReadOnlyCollection<string> known, IReadOnlyCollection<string> wanted)
    {
        var kept = current.Where(e => !known.Contains(e, StringComparer.OrdinalIgnoreCase) || wanted.Contains(e, StringComparer.OrdinalIgnoreCase));
        var added = wanted.Where(e => !string.IsNullOrWhiteSpace(e) && !known.Contains(e, StringComparer.OrdinalIgnoreCase));
        return [.. kept.Concat(added).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public static Guid? LinkedShareOf(HousingNpcScenario scene)
        => Guid.TryParseExact(scene.LinkedShareId, "N", out var id) ? id : null;

    public static bool IsStray(HousingNpcScenario scene, IReadOnlySet<Guid> knownPlaces)
        => !scene.LinkedShareIsDelegated
            && (scene.Entries.Count > 0 || LinkedShareOf(scene) != null)
            && (scene.PlaceId is not { } placeId || !knownPlaces.Contains(placeId));

    public static bool CanImport(HousingNpcScenario scene, IReadOnlyDictionary<Guid, HousingScenarioEntryDto> ownScenarios)
    {
        if (scene.LinkedShareIsDelegated || scene.PlaceId != null) return false;
        if (LinkedShareOf(scene) is not { } linked) return scene.Entries.Count > 0;
        return ownScenarios.TryGetValue(linked, out var share) && share.PlaceId == null && SharesArea(PlaceKey.From(share.Location), PlaceKey.From(scene));
    }

    public static bool CanComplete(PlaceEntryDto place, string uid)
        => place is { Audience: PlaceAudience.AsPublished, IsActive: true, FurnitureEnabled: true, NpcEnabled: true, DecorEnabled: true }
            && PlaceKey.From(place) is { } key
            && key.ToLegacyPlaceId(uid) == place.Id;

    public static Guid? PlaceFromShare(HousingNpcScenario scene, IReadOnlyDictionary<Guid, HousingScenarioEntryDto> ownScenarios,
        IReadOnlyDictionary<Guid, PlaceEntryDto> places)
    {
        if (scene.LinkedShareIsDelegated || LinkedShareOf(scene) is not { } linked) return null;
        if (scene.PlaceId is { } current && places.ContainsKey(current)) return null;
        if (!ownScenarios.TryGetValue(linked, out var share) || share.PlaceId is not { } placeId) return null;
        return places.TryGetValue(placeId, out var place) && SharesArea(PlaceKey.From(place), PlaceKey.From(scene)) ? placeId : null;
    }

    public static string? NameFrom(PlaceStrays content, IReadOnlyCollection<HousingScenarioEntryDto> published, IReadOnlyCollection<string> genericTitles)
    {
        if (published.MaxBy(s => s.CreatedUtc) is { } latest)
            return IsKnownToEveryVisitor(latest, content, published) ? ToName(latest.Description, genericTitles) : null;
        if (content.Furniture.Count > 0 || content.Decors.Count > 0) return null;

        var names = content.Scenes.Select(s => ToName(s.Title, genericTitles)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 1 ? names[0] : null;
    }

    private static bool IsKnownToEveryVisitor(HousingScenarioEntryDto scene, PlaceStrays content, IReadOnlyCollection<HousingScenarioEntryDto> published)
    {
        if (IsOpenToAll(scene.AllowedIndividuals, scene.AllowedSyncshells)) return true;

        var people = new HashSet<string>([.. scene.AllowedIndividuals ?? [], .. scene.AllowedEditors ?? []], StringComparer.OrdinalIgnoreCase);
        var syncshells = new HashSet<string>(scene.AllowedSyncshells ?? [], StringComparer.OrdinalIgnoreCase);
        return content.Furniture.All(s => IsCovered(s.AllowedIndividuals, s.AllowedSyncshells))
            && content.Decors.All(s => IsCovered(s.AllowedIndividuals, s.AllowedSyncshells))
            && published.All(s => IsCovered(s.AllowedIndividuals, s.AllowedSyncshells) && people.IsSupersetOf(s.AllowedEditors ?? []));

        bool IsCovered(IReadOnlyList<string>? individuals, IReadOnlyList<string>? groups)
            => !IsOpenToAll(individuals, groups) && people.IsSupersetOf(individuals ?? []) && syncshells.IsSupersetOf(groups ?? []);
    }

    private static bool IsOpenToAll(IReadOnlyList<string>? individuals, IReadOnlyList<string>? syncshells)
        => individuals is not { Count: > 0 } && syncshells is not { Count: > 0 };

    private static string? ToName(string? title, IReadOnlyCollection<string> genericTitles)
    {
        string name = PlaceTitleText.Typed(title);
        if (name.Length == 0 || genericTitles.Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
        if (name.Length <= MaxNameLength) return name;

        int end = char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
        int space = name.LastIndexOf(' ', end);
        return name[..(space >= MaxNameLength / 2 ? space : end)].TrimEnd();
    }
}
