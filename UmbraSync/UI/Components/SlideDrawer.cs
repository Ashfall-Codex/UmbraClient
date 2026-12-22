using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace UmbraSync.UI.Components;

public sealed class SlideDrawer
{
    private const float EstimatedHeight = 150f;

    private readonly SlideMotion _motion = new();
    private int _lastFrame;

    public void Draw(string id, bool open, Action draw)
    {
        int frame = ImGui.GetFrameCount();
        if (frame - _lastFrame > 1) _motion.Snap(open);
        _lastFrame = frame;

        _motion.Advance(open, ImGui.GetIO().DeltaTime, EstimatedHeight * ImGuiHelpers.GlobalScale);
        float height = _motion.VisibleHeight;
        if (height < 1f) return;

        float top = ImGui.GetCursorPosY();
        var flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        if (!open) flags |= ImGuiWindowFlags.NoInputs;

        using (ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero))
        using (var drawer = ImRaii.Child(id, new Vector2(0f, height), false, flags))
        {
            if (drawer)
            {
                float start = ImGui.GetCursorPosY() + _motion.ContentOffset;
                ImGui.SetCursorPosY(start);
                draw();
                _motion.Measure(ImGui.GetCursorPosY() - start);
            }
        }
        ImGui.SetCursorPosY(top + height);
    }
}
