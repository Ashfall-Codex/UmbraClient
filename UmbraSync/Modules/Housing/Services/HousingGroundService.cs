using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.Place;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.Services;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingGroundService(ILogger<HousingGroundService> logger, IDataManager gameData, DalamudUtilService dalamudUtil, UmbraConfigService config)
{
    private const long LifetimeMs = 250;
    private const int MaxNamesShown = 6;

    private (PlaceKey? Area, HousingGround? Ground, long At) _last = (null, null, -LifetimeMs);
    private string _logged = string.Empty;

    public static string PlacementHint => Loc.Get("Places.Ui.Npc.NotOwner.Outdoor", ReachRange);

    public static string ReachRange => DescribeReach(HousingGround.AllSizes);

    public bool IsOffOwnGround()
        => Here().Ground is { } ground && (dalamudUtil.GetPlayerPosition() is not { } position || !ground.IsWithinReach(position));

    private bool IsOtherCharacter(Guid shareId)
        => ShareAuthors.Of(config, shareId) is { Length: > 0 } author && dalamudUtil.GetPlayerPosition() != null && !string.Equals(author, dalamudUtil.GetPlayerName(), StringComparison.Ordinal);

    public bool IsOffGroundOf(IReadOnlyCollection<Vector3> published, Guid shareId)
        => IsOffOwnGround() && !(Here().Ground is { } ground && dalamudUtil.GetPlayerPosition() is { } position && ground.AllowsAuthor([position], published, IsOtherCharacter(shareId)));

    public string PlacementHintFor(IReadOnlyCollection<Vector3> published, Guid shareId)
        => Here().Ground?.IsAuthorAway(published, IsOtherCharacter(shareId)) == true ? Loc.Get("Places.Ui.Npc.AuthorAway") : PlacementHint;

    public Task<string> GetCharacterNameAsync() => dalamudUtil.RunOnFrameworkThread(() => dalamudUtil.GetPlayerPosition() == null ? string.Empty : dalamudUtil.GetPlayerName());

    public async Task<string?> FindCreationRefusalAsync(PlaceKey? place, string notHereKey, string notOwnerKey)
    {
        if (place is not { Kind: PlaceKind.Indoor } home) return null;
        var (isHere, hasRights) = await dalamudUtil.RunOnFrameworkThread(() => (PlaceKey.From(dalamudUtil.GetMapData()) == home, dalamudUtil.OwnsCurrentHouse())).ConfigureAwait(false);
        if (isHere && hasRights) return null;
        logger.LogInformation("Première publication refusée : sur place {IsHere}, droits sur le logement {HasRights}", isHere, hasRights);
        return Loc.Get(isHere ? notOwnerKey : notHereKey);
    }

    public string? ToleratedNotice()
        => Here().Ground is { } ground && dalamudUtil.GetPlayerPosition() is { } position && ground.RefusalOf(position) == GroundRefusal.Neighbour
            ? Loc.Get("Places.Ui.Ground.Tolerated", ground.CloserNeighbour(position) + 1)
            : null;

    public Task<bool> IsOffOwnSideAsync() => dalamudUtil.RunOnFrameworkThread(()
        => Here().Ground is { } ground && (dalamudUtil.GetPlayerPosition() is not { } position || !ground.IsOwnSide(position)));

    public Task<bool> IsOffOwnGroundAsync() => dalamudUtil.RunOnFrameworkThread(IsOffOwnGround);

    public static HousingGround? GroundOf(DalamudUtilService dalamudUtil, uint district)
        => dalamudUtil.GetPlotCenters(district) is { Count: > 0 } plots ? new HousingGround(plots, dalamudUtil.GetHouseSizes(district), new HashSet<int>(), district) : null;

    public bool Refuses(Vector3 from, Vector3 to) => Here().Ground is { } ground && ground.IsWithinReach(from) && !ground.IsWithinReach(to);

    public static bool IsInWard(PlaceKey place, PlaceKey? here)
        => here is { Kind: PlaceKind.Outdoor } area && area.World == place.World && area.District == place.District && area.Ward == place.Ward;

    public async Task<GroundProblem?> FindProblemAsync(PlaceKey? place, IReadOnlyCollection<GroundElement> elements, string? delegatedKey = null,
        IReadOnlyList<Vector3>? published = null, string notHereKey = "Places.Ui.Npc.NotHere", string? tooFarHintKey = null, string? acceptedProblem = null,
        Func<Task<IReadOnlyList<Vector3>?>>? readAuthorSpots = null, Guid shareId = default)
    {
        if (place is { Kind: PlaceKind.Indoor } or { IsResidential: false }) return null;

        var (area, ground) = await dalamudUtil.RunOnFrameworkThread(Here).ConfigureAwait(false);
        if (place is { } expected && !IsInWard(expected, area)) return new GroundProblem(Loc.Get(notHereKey));
        if (ground == null) return null;

        if (delegatedKey != null)
        {
            if (ground.StaysOn([.. elements.SelectMany(e => e.Points)], published ?? [])) return null;
            logger.LogInformation("Envoi refusé : éléments hors du terrain publié");
            return new GroundProblem(Loc.Get(delegatedKey, ReachRange));
        }

        var tooFar = elements.Where(e => e.Points.Any(p => ground.RefusalOf(p) == GroundRefusal.TooFar)).ToList();
        var amongNeighbours = elements.Except(tooFar).Where(e => e.Points.Any(p => ground.RefusalOf(p) == GroundRefusal.TooFarAmongNeighbours)).ToList();
        var neighbour = elements.Except(tooFar).Except(amongNeighbours).Where(e => e.Points.Any(p => ground.RefusalOf(p) == GroundRefusal.Neighbour)).ToList();
        if (neighbour.Count == 0 && amongNeighbours.Count == 0 && tooFar.Count == 0) return null;

        bool isAuthorAway = false;
        if (readAuthorSpots != null && await readAuthorSpots().ConfigureAwait(false) is { } authorSpots)
        {
            bool isOther = await dalamudUtil.RunOnFrameworkThread(() => IsOtherCharacter(shareId)).ConfigureAwait(false);
            if (ground.AllowsAuthor([.. elements.SelectMany(e => e.Points)], authorSpots, isOther)) return null;
            isAuthorAway = ground.IsAuthorAway(authorSpots, isOther);
        }

        if (tooFar.Count == 0 && amongNeighbours.Count == 0)
        {
            string message = Loc.Get("Places.Ui.Ground.ToConfirm") + " " + DescribeNeighbour(ground, neighbour);
            return string.Equals(message, acceptedProblem, StringComparison.Ordinal) ? null : new GroundProblem(message, CanOverride: true);
        }

        logger.LogInformation("Publication refusée : {Neighbour} élément(s) plus proches d'un voisin, {AmongNeighbours} trop loin chez les voisins, {TooFar} trop loin de la maison", neighbour.Count, amongNeighbours.Count, tooFar.Count);
        if (isAuthorAway) return new GroundProblem(Loc.Get("Places.Ui.Ground.AuthorAway", ReachRange));
        List<string> problems = [];
        if (neighbour.Count > 0) problems.Add(DescribeNeighbour(ground, neighbour));
        var sizes = ground.GetOwnedSizes() is { Count: > 0 } owned ? owned : HousingGround.AllSizes;
        if (amongNeighbours.Count > 0)
            problems.Add(Loc.Get("Places.Ui.Ground.TooFarAmongNeighbours", string.Join(" / ", sizes.Select(size => HousingGround.NeighbourReachOf(ground.District, size))), Describe(amongNeighbours)));
        if (tooFar.Count > 0) problems.Add(Loc.Get("Places.Ui.Ground.TooFar", DescribeReach(sizes), Describe(tooFar)));
        if (tooFar.Count > 0 && tooFarHintKey != null) problems.Add(Loc.Get(tooFarHintKey));
        return new GroundProblem(Loc.Get("Places.Ui.Ground.Refused") + " " + string.Join(' ', problems));
    }

    public static string DetailOf(string problem)
    {
        string question = Loc.Get("Places.Ui.Ground.ToConfirm");
        return problem.StartsWith(question, StringComparison.Ordinal) ? problem[question.Length..].TrimStart() : problem;
    }

    private static string DescribeReach(IReadOnlyList<HouseSize> sizes) => string.Join(" / ", sizes.Select(HousingGround.ReachOf));

    private static string DescribeNeighbour(HousingGround ground, List<GroundElement> elements)
        => Loc.Get("Places.Ui.Ground.Neighbour",
            string.Join(", ", elements.SelectMany(e => e.Points).Select(ground.CloserNeighbour).OfType<int>().Distinct().Order().Select(plot => plot + 1)), Describe(elements));

    private static string Describe(List<GroundElement> elements)
    {
        string[] names = [.. elements.Select(e => e.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal)];
        List<string> parts = [.. names.Take(MaxNamesShown)];
        if (names.Length > MaxNamesShown) parts.Add(Loc.Get("Places.Ui.Ground.Others", names.Length - MaxNamesShown));
        int unnamed = elements.Count(e => string.IsNullOrWhiteSpace(e.Name));
        if (unnamed > 0) parts.Add(Loc.Get("Places.Ui.Ground.Unnamed", unnamed));
        return string.Join(", ", parts);
    }

    private (PlaceKey? Area, HousingGround? Ground) Here()
    {
        long now = Environment.TickCount64;
        if (now - _last.At < LifetimeMs) return (_last.Area, _last.Ground);

        PlaceKey? area = OutdoorAreas.Normalize(dalamudUtil.GetMapData()) is { } location && OutdoorAreas.IsResidential(location) ? PlaceKey.From(location) : null;
        HousingGround? ground = null;
        if (area is { } here)
        {
            ground = new HousingGround(HousingFurnitureRedrawService.ReadPlots(gameData, here.District), dalamudUtil.GetHouseSizes(here.District),
                dalamudUtil.GetOwnedPlotsHere(here.District, here.World), here.District);
            LogGround(here, ground);
        }
        _last = (area, ground, now);
        return (area, ground);
    }

    private void LogGround(PlaceKey here, HousingGround ground)
    {
        int nearest = dalamudUtil.GetPlayerPosition() is { } position ? HousingShareSpots.PlotAt(ground.Plots, position) : -1;
        string state = $"quartier {here.District}, secteur {here.Ward}, terrains autorisés [{string.Join(", ", ground.Owned.Order().Select(p => p + 1))}] ({string.Join(", ", ground.GetOwnedSizes())}), terrain le plus proche {nearest + 1}, terrain selon le jeu {dalamudUtil.GetCurrentPlotIndex() + 1}";
        if (string.Equals(state, _logged, StringComparison.Ordinal)) return;
        _logged = state;
        logger.LogDebug("Périmètre des maisons : {State}", state);
    }
}
