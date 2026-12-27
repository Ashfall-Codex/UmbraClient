using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.Place;
using UmbraSync.Localization;
using UmbraSync.Services;
using HousingMapMarkerRow = Lumina.Excel.Sheets.HousingMapMarkerInfo;

namespace UmbraSync.Modules.Housing.Services;

public sealed class HousingGroundService(ILogger<HousingGroundService> logger, IDataManager gameData, DalamudUtilService dalamudUtil)
{
    private const long LifetimeMs = 250;
    private const int MaxNamesShown = 6;

    private (PlaceKey? Area, HousingGround? Ground, long At) _last = (null, null, -LifetimeMs);
    private string _logged = string.Empty;

    public static string PlacementHint => Loc.Get("Places.Ui.Npc.NotOwner.Outdoor", HousingGround.Reach, HousingGround.NeighbourMargin);

    public bool IsOffOwnGround()
        => Here().Ground is { } ground && (dalamudUtil.GetPlayerPosition() is not { } position || !ground.IsWithinReach(position));

    public Task<bool> IsOffOwnSideAsync() => dalamudUtil.RunOnFrameworkThread(()
        => Here().Ground is { } ground && (dalamudUtil.GetPlayerPosition() is not { } position || !ground.IsOwnSide(position)));

    public Task<bool> IsOffOwnGroundAsync() => dalamudUtil.RunOnFrameworkThread(IsOffOwnGround);

    public bool Refuses(Vector3 from, Vector3 to) => Here().Ground is { } ground && ground.IsWithinReach(from) && !ground.IsWithinReach(to);

    public static bool IsInWard(PlaceKey place, PlaceKey? here)
        => here is { Kind: PlaceKind.Outdoor } area && area.World == place.World && area.District == place.District && area.Ward == place.Ward;

    public async Task<GroundProblem?> FindProblemAsync(PlaceKey? place, IReadOnlyCollection<GroundElement> elements, string? delegatedKey = null,
        IReadOnlyList<Vector3>? published = null, string notHereKey = "Places.Ui.Npc.NotHere", string? tooFarHintKey = null, string? acceptedProblem = null)
    {
        if (place is { Kind: PlaceKind.Indoor } or { IsResidential: false }) return null;

        var (area, ground) = await dalamudUtil.RunOnFrameworkThread(Here).ConfigureAwait(false);
        if (place is { } expected && !IsInWard(expected, area)) return new GroundProblem(Loc.Get(notHereKey));
        if (ground == null) return null;

        if (delegatedKey != null)
        {
            if (ground.StaysOn([.. elements.SelectMany(e => e.Points)], published ?? [])) return null;
            logger.LogInformation("Envoi refusé : éléments hors du terrain publié");
            return new GroundProblem(Loc.Get(delegatedKey, HousingGround.Reach));
        }

        var tooFar = elements.Where(e => e.Points.Any(p => ground.RefusalOf(p) == GroundRefusal.TooFar)).ToList();
        var neighbour = elements.Except(tooFar).Where(e => e.Points.Any(p => ground.RefusalOf(p) == GroundRefusal.Neighbour)).ToList();
        if (neighbour.Count == 0 && tooFar.Count == 0) return null;

        if (tooFar.Count == 0)
        {
            string message = Loc.Get("Places.Ui.Ground.ToConfirm") + " " + Loc.Get("Places.Ui.Ground.Neighbour", HousingGround.NeighbourMargin, Describe(neighbour));
            return string.Equals(message, acceptedProblem, StringComparison.Ordinal) ? null : new GroundProblem(message, CanOverride: true);
        }

        logger.LogInformation("Publication refusée : {Neighbour} élément(s) trop près d'un voisin, {TooFar} trop loin de la maison", neighbour.Count, tooFar.Count);
        List<string> problems = [];
        if (neighbour.Count > 0) problems.Add(Loc.Get("Places.Ui.Ground.Neighbour", HousingGround.NeighbourMargin, Describe(neighbour)));
        problems.Add(Loc.Get("Places.Ui.Ground.TooFar", HousingGround.Reach, Describe(tooFar)));
        if (tooFarHintKey != null) problems.Add(Loc.Get(tooFarHintKey));
        return new GroundProblem(Loc.Get("Places.Ui.Ground.Refused") + " " + string.Join(' ', problems));
    }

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
            ground = new HousingGround(HousingFurnitureRedrawService.ReadPlots(gameData, here.District), dalamudUtil.GetOwnedPlotsHere(here.District, here.World));
            LogGround(here, ground);
        }
        _last = (area, ground, now);
        return (area, ground);
    }

    private void LogGround(PlaceKey here, HousingGround ground)
    {
        int nearest = dalamudUtil.GetPlayerPosition() is { } position ? HousingShareSpots.PlotAt(ground.Plots, position) : -1;
        string state = $"quartier {here.District}, secteur {here.Ward}, terrains autorisés [{string.Join(", ", ground.Owned.Order().Select(p => p + 1))}], terrain le plus proche {nearest + 1}, terrain selon le jeu {dalamudUtil.GetCurrentPlotIndex() + 1}";
        if (string.Equals(state, _logged, StringComparison.Ordinal)) return;
        _logged = state;
        logger.LogDebug("Périmètre des maisons : {State}", state);
    }
}
