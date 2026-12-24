using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using System.Numerics;

namespace UmbraSync.UI.Components;

internal static class IconTile
{
    public static void Draw(IFontHandle iconFont, FontAwesomeIcon icon, Vector2 min, float size, Vector4 color)
    {
        ImGui.GetWindowDrawList().AddRectFilled(min, min + new Vector2(size, size), ImGui.GetColorU32(color with { W = 0.18f }),
            UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale);
        DrawGlyph(iconFont, icon, min + (new Vector2(size, size) - UiSharedService.GetIconSize(icon)) / 2f, color);
    }

    public static void DrawGlyph(IFontHandle iconFont, FontAwesomeIcon icon, Vector2 position, Vector4 color)
    {
        using var font = iconFont.Push();
        ImGui.GetWindowDrawList().AddText(new Vector2(MathF.Round(position.X), MathF.Round(position.Y)), ImGui.GetColorU32(color), icon.ToIconString());
    }
}
