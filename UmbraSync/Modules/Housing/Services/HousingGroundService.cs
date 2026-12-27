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

    private (PlaceKey? Area, HousingGround? Ground, long At) _last = (null, null, -LifetimeMs);
    private string _logged = string.Empty;

    public static string PlacementHint => Loc.Get("Places.Ui.Npc.NotOwner.Outdoor", HousingGround.Reach);

    public bool IsOffOwnGround()
        => Here().Ground is { } ground && (dalamudUtil.GetPlayerPosition() is not { } position || !ground.Allows(position));

    public Task<bool> IsOffOwnGroundAsync() => dalamudUtil.RunOnFrameworkThread(IsOffOwnGround);

    public bool Refuses(Vector3 from, Vector3 to) => Here().Ground is { } ground && ground.Allows(from) && !ground.Allows(to);

    public static bool IsInWard(PlaceKey place, PlaceKey? here)
        => here is { Kind: PlaceKind.Outdoor } area && area.World == place.World && area.District == place.District && area.Ward == place.Ward;

    public async Task<string?> FindProblemAsync(PlaceKey? place, IReadOnlyCollection<Vector3> points, bool isDelegated = false, string problemKey = "Places.Ui.Ground.TooFar",
        IReadOnlyList<Vector3>? published = null, string notHereKey = "Places.Ui.Npc.NotHere")
    {
        if (place is { Kind: PlaceKind.Indoor } or { IsResidential: false }) return null;

        var (area, ground) = await dalamudUtil.RunOnFrameworkThread(Here).ConfigureAwait(false);
        if (place is { } expected && !IsInWard(expected, area)) return Loc.Get(notHereKey);
        if (ground == null) return null;

        if (isDelegated ? ground.StaysOn(points, published ?? []) : points.All(ground.Allows)) return null;
        logger.LogInformation("Publication refusée : éléments hors du périmètre de la maison");
        return Loc.Get(problemKey, HousingGround.Reach);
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
