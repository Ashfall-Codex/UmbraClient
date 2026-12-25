using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.UI;

public sealed class PlaceTitleOverlayUi : WindowMediatorSubscriberBase
{
    private readonly PlaceTitleService _titles;
    private readonly IUiBuilder _uiBuilder;

    public PlaceTitleOverlayUi(ILogger<PlaceTitleOverlayUi> logger, MareMediator mediator, PlaceTitleService titles, IUiBuilder uiBuilder,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "###UmbraSyncPlaceTitle", performanceCollectorService)
    {
        _titles = titles;
        _uiBuilder = uiBuilder;

        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        ForceMainWindow = true;
        IsOpen = true;

        Flags |= ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove;
    }

    public override bool DrawConditions() => _titles.IsShowing;

    protected override void DrawInternal()
    {
        if (_titles.NextFrame(Environment.TickCount64, _uiBuilder.ShouldUseReducedMotion) is not { } frame) return;

        var viewport = ImGui.GetMainViewport();
        var (min, max) = PlaceTitleLayout.Of(viewport.Pos, viewport.Size, frame.Motion.Zoom);
        var drawList = frame.IsPreview ? ImGui.GetForegroundDrawList(viewport) : ImGui.GetBackgroundDrawList(viewport);
        drawList.AddImage(frame.Texture.Handle, min, max, Vector2.Zero, Vector2.One, ImGui.ColorConvertFloat4ToU32(Vector4.One with { W = frame.Motion.Opacity }));
    }
}
