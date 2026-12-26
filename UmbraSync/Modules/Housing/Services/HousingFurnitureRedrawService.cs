using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.Services;
using HousingFurnitureRow = Lumina.Excel.Sheets.HousingFurniture;
using HousingMapMarkerRow = Lumina.Excel.Sheets.HousingMapMarkerInfo;
using HousingYardObjectRow = Lumina.Excel.Sheets.HousingYardObject;

namespace UmbraSync.Modules.Housing.Services;

/// <summary>
/// Recharge les seuls meubles qu'un partage housing modifie.
///
/// « /penumbra redraw furniture » recharge tous les meubles de la pièce. Un meuble rechargé de cette
/// façon perd le revêtement posé dessus : les cloisons tapissées redevenaient nues chez le
/// propriétaire comme chez les visiteurs, alors que le partage ne les concernait pas (issue #102).
/// </summary>
public sealed class HousingFurnitureRedrawService
{
    private const uint IndoorFurnitureRowBase = 0x30000;
    private const uint OutdoorFurnitureRowBase = 0x20000;
    private const int PlotsPerWard = 60;

    private readonly ILogger<HousingFurnitureRedrawService> _logger;
    private readonly IDataManager _gameData;
    private readonly DalamudUtilService _dalamudUtil;
    private ModelLookup? _indoorModels;
    private ModelLookup? _outdoorModels;

    private sealed record ModelLookup(uint RowBase, Dictionary<uint, ushort> ByRow, Dictionary<uint, ushort> ByItem);
    private sealed record PlacedModels(List<nint> Targeted, int Placed, int Identified);

    public HousingFurnitureRedrawService(ILogger<HousingFurnitureRedrawService> logger, IDataManager gameData,
        DalamudUtilService dalamudUtil)
    {
        _logger = logger;
        _gameData = gameData;
        _dalamudUtil = dalamudUtil;
    }

    /// <returns>Nombre de meubles rechargés.</returns>
    public async Task<int> RedrawAsync(HousingRedrawTarget target)
    {
        if (target.ModelKeys.Count == 0) return 0;

        return await _dalamudUtil.RunOnFrameworkThread(() => RedrawOnFrameworkThread(target)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Vector3>> LocateOnPlotAsync(HousingRedrawTarget target, uint territoryId)
    {
        if (await _dalamudUtil.GetPlayerTransformAsync().ConfigureAwait(false) is not { } owner) return [];

        var furniture = await _dalamudUtil.RunOnFrameworkThread(() => PositionsOnFrameworkThread(target)).ConfigureAwait(false);
        var spots = HousingShareSpots.OnPlotOf(owner.Position, ReadPlots(_gameData, territoryId), furniture);
        _logger.LogInformation("Position des meubles partagés : {Spots} point(s) retenu(s), {Placed} meuble(s) visé(s) dans le quartier", spots.Count, furniture.Count);
        return spots;
    }

    public static Vector3[] ReadPlots(IDataManager gameData, uint territoryId)
        => gameData.GetSubrowExcelSheet<HousingMapMarkerRow>().GetRowOrDefault(territoryId) is { } plots
            ? [.. plots.Take(PlotsPerWard).Select(p => new Vector3(p.X, p.Y, p.Z))]
            : [];

    private unsafe List<Vector3> PositionsOnFrameworkThread(HousingRedrawTarget target)
    {
        List<Vector3> positions = [];
        if (FindOnFrameworkThread(target) is not { } models) return positions;
        foreach (nint address in models.Targeted) positions.Add(((GameObject*)address)->Position);
        return positions;
    }

    private unsafe int RedrawOnFrameworkThread(HousingRedrawTarget target)
    {
        if (FindOnFrameworkThread(target) is not { } models) return 0;

        foreach (nint address in models.Targeted) ((GameObject*)address)->DisableDraw();

        _logger.LogInformation("Redraw housing ciblé : {Redrawn} meuble(s) rechargé(s) sur {Placed} posés ({Identified} identifiés, modèle(s) visés : {Keys})",
            models.Targeted.Count, models.Placed, models.Identified, string.Join(", ", target.ModelKeys));
        return models.Targeted.Count;
    }

    private unsafe PlacedModels? FindOnFrameworkThread(HousingRedrawTarget target)
    {
        var housingManager = HousingManager.Instance();
        if (housingManager == null || housingManager->CurrentTerritory == null) return null;

        var territoryType = housingManager->CurrentTerritory->GetTerritoryType();
        if (territoryType != (target.Outdoor ? HousingTerritoryType.Outdoor : HousingTerritoryType.Indoor)) return null;

        var furnitureManager = target.Outdoor
            ? &((OutdoorTerritory*)housingManager->CurrentTerritory)->FurnitureManager
            : &((IndoorTerritory*)housingManager->CurrentTerritory)->FurnitureManager;
        var models = target.Outdoor ? _outdoorModels ??= ReadOutdoorModels() : _indoorModels ??= ReadIndoorModels();
        var objects = furnitureManager->ObjectManager.ObjectArray.Objects;
        List<nint> targeted = [];
        int placed = 0;
        int identified = 0;
        int sampled = 0;

        foreach (ref var furniture in furnitureManager->FurnitureMemory)
        {
            if (furniture.Index < 0 || furniture.Index >= objects.Length) continue;

            var gameObject = objects[furniture.Index].Value;
            if (gameObject == null) continue;
            placed++;

            if (!TryGetModelKey(models, gameObject->BaseId, furniture.Id, out var modelKey))
            {
                // Quelques exemples suffisent à comprendre un identifiant qu'on ne sait pas lire.
                if (sampled++ < 3)
                    _logger.LogInformation("Redraw housing ciblé : meuble non identifié (Id={Id}, BaseId={BaseId})", furniture.Id, gameObject->BaseId);
                continue;
            }
            identified++;

            if (target.ModelKeys.Contains(modelKey)) targeted.Add((nint)gameObject);
        }

        return new PlacedModels(targeted, placed, identified);
    }

    private ModelLookup ReadIndoorModels()
        => ReadModels(IndoorFurnitureRowBase, _gameData.GetExcelSheet<HousingFurnitureRow>().Select(r => (r.RowId, r.Item.RowId, r.ModelKey)));

    private ModelLookup ReadOutdoorModels()
        => ReadModels(OutdoorFurnitureRowBase, _gameData.GetExcelSheet<HousingYardObjectRow>().Select(r => (r.RowId, r.Item.RowId, r.ModelKey)));

    private static ModelLookup ReadModels(uint rowBase, IEnumerable<(uint Row, uint Item, ushort ModelKey)> rows)
    {
        var lookup = new ModelLookup(rowBase, [], []);
        foreach (var (row, item, modelKey) in rows)
        {
            lookup.ByRow[row] = modelKey;
            if (item != 0) lookup.ByItem[item] = modelKey;
        }
        return lookup;
    }

    // Selon le champ lu, un meuble posé est désigné par sa ligne de la feuille HousingFurniture,
    // par cette ligne sans sa base, ou par l'objet d'inventaire. On essaie du plus sûr au moins sûr.
    private static bool TryGetModelKey(ModelLookup models, uint baseId, uint furnitureId, out ushort modelKey)
    {
        var (rowBase, byRow, byItem) = models;

        if (byRow.TryGetValue(baseId, out modelKey) || byRow.TryGetValue(furnitureId, out modelKey)) return true;
        if (byItem.TryGetValue(baseId, out modelKey) || byItem.TryGetValue(furnitureId, out modelKey)) return true;
        if (baseId != 0 && byRow.TryGetValue(baseId + rowBase, out modelKey)) return true;
        if (furnitureId != 0 && byRow.TryGetValue(furnitureId + rowBase, out modelKey)) return true;

        modelKey = 0;
        return false;
    }
}
