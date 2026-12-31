using System.Numerics;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.API.Dto.HousingShare;
using UmbraSync.API.Dto.StageShare;

namespace UmbraSync.Modules.Housing.Services;

public sealed class VisitShareSource(HousingShareManager furniture, HousingScenarioManager scenarios, StageShareManager stages)
{
    public IEnumerable<VisitShare> At(PlaceKey here)
    {
        var address = here.Area;
        foreach (var share in furniture.AvailableHere)
            if (IsAt(share.Location, here)) yield return From(share) with { Address = address };
        foreach (var share in scenarios.AvailableHere)
            if (IsAt(share.Location, here)) yield return From(share) with { Address = address };
        foreach (var share in stages.AvailableStages)
            if (PlaceKey.From(share.Location)?.Area == address) yield return From(share) with { Address = address };
    }

    public bool IsShown(VisitShare share) => ShownSpotsOf(share) != null;

    public IReadOnlyList<Vector3>? ShownSpotsOf(VisitShare share) => share.Element switch
    {
        PlaceElement.Furniture => furniture.Shown is { } shown && shown.ShareId == share.Id ? shown.Spots : null,
        PlaceElement.Npc => scenarios.ShownSpotsOf(share.Id),
        _ => stages.AppliedStages.FirstOrDefault(a => a.Visible && a.ShareId == share.Id)?.Spots,
    };

    public bool IsSceneCovered(VisitShare share) => share.Element == PlaceElement.Npc && scenarios.IsCoveredByCopy(share.Id);

    public IReadOnlyList<Vector3>? CopySpotsOf(VisitShare share) => share.Element == PlaceElement.Npc ? scenarios.CopySpotsOf(share.Id) : null;

    public Task UncoverScenesAsync() => scenarios.UncoverAsync();

    public Task UncoverAsync(VisitShare share) => share.Element == PlaceElement.Npc ? scenarios.UncoverAsync(share.Id) : Task.CompletedTask;

    public bool CanShow(PlaceElement element) => element != PlaceElement.Decor || stages.IsStagehandAvailable;

    public bool Replaces(VisitShare share) => share.Element switch
    {
        PlaceElement.Furniture => furniture is { IsApplied: true, IsCleanupPending: false } && furniture.AppliedShareId != share.Id,
        PlaceElement.Npc => scenarios.IsApplied && scenarios.AppliedShareId != share.Id,
        _ => stages.AppliedStages.Count(a => a.Visible && a.ShareId != share.Id) >= stages.MaxShown,
    };

    public bool ShowsFurnitureOf(string uid)
        => furniture is { IsApplied: true, IsCleanupPending: false } && string.Equals(furniture.AppliedShareOwnerUid, uid, StringComparison.Ordinal);

    public IEnumerable<StageShareManager.AppliedStage> UnlistedDecorsShown(string uid)
        => stages.AppliedStages.Where(a => a.Visible && !stages.IsOwnHere(a) && (string.Equals(a.OwnerUid, uid, StringComparison.Ordinal) || stages.AvailableStages.All(s => s.Id != a.ShareId)));

    public Task<IReadOnlyList<Vector3>?> LocateAsync(VisitShare share, CancellationToken token) => share.Element switch
    {
        PlaceElement.Furniture => furniture.LocateAsync(share.Id, token),
        PlaceElement.Npc => scenarios.LocateAsync(share.Id, token),
        _ => stages.LocateAsync(share.Id, token),
    };

    public Task ShowAsync(VisitShare share) => share.Element switch
    {
        PlaceElement.Furniture => furniture.ShowAvailableAsync(share.Id),
        PlaceElement.Npc => scenarios.ShowAvailableAsync(share.Id),
        _ => stages.ShowStageAsync(share.Id),
    };

    public Task HideAsync(VisitShare share) => share.Element switch
    {
        PlaceElement.Furniture => furniture.HideAsync(share.Id),
        PlaceElement.Npc => scenarios.HideAsync(share.Id),
        _ => stages.HideStageAsync(share.Id),
    };

    public Task<bool> IsReadableAsync(VisitShare share, CancellationToken token) => share.Element switch
    {
        PlaceElement.Furniture => furniture.IsReadableAsync(share.Id, token),
        PlaceElement.Npc => scenarios.IsReadableAsync(share.Id, token),
        _ => stages.IsReadableAsync(share.Id, token),
    };

    public Task<IReadOnlyDictionary<string, long>?> MeasureAsync(VisitShare share, CancellationToken token) => share.Element switch
    {
        PlaceElement.Furniture => furniture.MeasureAsync(share.Id, token),
        PlaceElement.Npc => scenarios.MeasureAsync(share.Id, token),
        _ => stages.MeasureAsync(share.Id, token),
    };

    public string? ErrorOf(PlaceElement element) => element switch
    {
        PlaceElement.Furniture => furniture.LastError,
        PlaceElement.Npc => scenarios.LastError,
        _ => stages.LastError,
    };

    private static bool IsAt(LocationInfo location, PlaceKey here) => PlaceKey.From(location)?.Area == here.Area;

    private static VisitShare From(HousingShareEntryDto share)
        => new(share.Id, PlaceElement.Furniture, share.OwnerUid ?? string.Empty, share.CreatedUtc)
        {
            ModifiedUtc = share.UpdatedUtc ?? share.CreatedUtc,
            OwnerAlias = share.OwnerAlias ?? string.Empty,
            Description = share.Description ?? string.Empty,
            PlaceId = share.PlaceId,
            PlaceName = PlaceTitleText.WithoutMark(share.PlaceName),
            Title = PlaceTitleText.TitleOf(share.PlaceName),
        };

    private static VisitShare From(HousingScenarioEntryDto share)
        => new(share.Id, PlaceElement.Npc, share.OwnerUid ?? string.Empty, share.CreatedUtc)
        {
            ModifiedUtc = share.UpdatedUtc ?? share.CreatedUtc,
            OwnerAlias = share.OwnerAlias ?? string.Empty,
            Description = share.Description ?? string.Empty,
            PlaceId = share.PlaceId,
            PlaceName = PlaceTitleText.WithoutMark(share.PlaceName),
            Title = PlaceTitleText.TitleOf(share.PlaceName),
        };

    private static VisitShare From(StageShareEntryDto share)
        => new(share.Id, PlaceElement.Decor, share.OwnerUid ?? string.Empty, share.CreatedUtc)
        {
            ModifiedUtc = share.UpdatedUtc ?? share.CreatedUtc,
            OwnerAlias = share.OwnerAlias ?? string.Empty,
            Description = share.StageName ?? string.Empty,
            PlaceId = share.PlaceId,
            PlaceName = PlaceTitleText.WithoutMark(share.PlaceName),
            Title = PlaceTitleText.TitleOf(share.PlaceName),
        };
}
