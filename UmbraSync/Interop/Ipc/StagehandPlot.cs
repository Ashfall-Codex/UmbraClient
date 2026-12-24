using UmbraSync.API.Dto.StageShare;

namespace UmbraSync.Interop.Ipc;

public static class StagehandPlot
{
    private const int FirstSubdivisionPlotIndex = 30;
    private const int Subdivision = 2;

    public static StageLocationDto Correct(StageLocationDto location, int plotIndex)
        => plotIndex == FirstSubdivisionPlotIndex && location is { DivisionId: 1, HouseId: 1, RoomId: >= 0 } ? location with { DivisionId = Subdivision } : location;
}
