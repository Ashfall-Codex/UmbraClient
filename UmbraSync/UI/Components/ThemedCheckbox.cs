using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace UmbraSync.UI.Components;

public static class ThemedCheckbox
{
    public static bool Draw(string label, ref bool value)
    {
        Vector4 accent = UiSharedService.AccentColor;
        Vector4 accentLit = Vector4.Lerp(accent, UiSharedService.ThemeSwitchKnobOn, 0.15f);

        using var borderSize = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, MathF.Max(1f, 1.5f * ImGuiHelpers.GlobalScale));
        using var colors = ImRaii.PushColor(ImGuiCol.Border, value ? accent : UiSharedService.ThemeTextAccent)
            .Push(ImGuiCol.FrameBg, value ? accent : UiSharedService.ThemeWindowBg)
            .Push(ImGuiCol.FrameBgHovered, value ? accentLit : UiSharedService.ThemeFrameBgHovered)
            .Push(ImGuiCol.FrameBgActive, value ? accentLit : UiSharedService.ThemeFrameBgActive)
            .Push(ImGuiCol.CheckMark, UiSharedService.ThemeSwitchKnobOn);

        return ImGui.Checkbox(label, ref value);
    }
}
