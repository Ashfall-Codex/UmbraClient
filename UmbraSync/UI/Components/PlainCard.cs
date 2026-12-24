using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Numerics;

namespace UmbraSync.UI.Components;

internal sealed class PlainCard
{
    private Vector2 _start;
    private float _width;

    public void Begin()
    {
        var drawList = ImGui.GetWindowDrawList();
        _start = ImGui.GetCursorScreenPos();
        _width = ImGui.GetContentRegionAvail().X;
        drawList.ChannelsSplit(2);
        drawList.ChannelsSetCurrent(1);
        ImGuiHelpers.ScaledDummy(1f);
    }

    public void End()
    {
        float scale = ImGuiHelpers.GlobalScale;
        ImGuiHelpers.ScaledDummy(1f);
        var drawList = ImGui.GetWindowDrawList();
        var max = new Vector2(_start.X + _width, ImGui.GetCursorScreenPos().Y);
        drawList.ChannelsSetCurrent(0);
        drawList.AddRectFilled(_start, max, ImGui.GetColorU32(UiSharedService.ThemeCardBg), UiSharedService.RadiusCard * scale);
        drawList.AddRect(_start, max, ImGui.GetColorU32(UiSharedService.ThemeCardBorder), UiSharedService.RadiusCard * scale);
        drawList.ChannelsMerge();
        ImGuiHelpers.ScaledDummy(6f);
    }
}
