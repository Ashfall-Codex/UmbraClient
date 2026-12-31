using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace UmbraSync.UI.Components;


internal static class UnderlineTabs
{
    public static void Draw(string id, string[] labels, FontAwesomeIcon[] icons, ref int active)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        float underline = 2f * scale;
        float height = ImGui.GetFrameHeight() + (6f * scale);
        float gap = 5f * scale;
        float inset = 6f * scale;
        var widths = MeasureTabs(labels, icons, width, gap, inset, out bool showIcons);

        drawList.AddLine(new Vector2(origin.X, origin.Y + height - (0.5f * scale)),
            new Vector2(origin.X + width, origin.Y + height - (0.5f * scale)),
            ImGui.GetColorU32(UiSharedService.ThemeSeparator), scale);

        float left = 0f;
        for (int i = 0; i < labels.Length; i++)
        {
            using var tabId = ImRaii.PushId(i);
            float tabWidth = widths[i];
            var min = origin + new Vector2(left, 0f);
            left += tabWidth;
            ImGui.SetCursorScreenPos(min);
            bool clicked = ImGui.InvisibleButton($"##{id}", new Vector2(tabWidth, height));
            bool hovered = ImGui.IsItemHovered();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (clicked) active = i;
            bool isActive = active == i;

            Vector4 textTint;
            if (isActive) textTint = UiSharedService.AccentColor;
            else if (hovered) textTint = UiSharedService.ThemeNavTextHovered;
            else textTint = UiSharedService.ThemeNavText;
            var textColor = ImGui.GetColorU32(textTint);
            string icon = icons[i].ToIconString();
            var iconSize = showIcons ? IconSize(icons[i]) : Vector2.Zero;
            float iconWidth = showIcons ? iconSize.X + gap : 0f;
            var label = UiSharedService.TruncateToWidth(labels[i], tabWidth - iconWidth);
            var labelSize = ImGui.CalcTextSize(label);
            float x = min.X + ((tabWidth - (iconWidth + labelSize.X)) / 2f);
            float contentHeight = height - underline;

            if (showIcons)
            {
                using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
                drawList.AddText(new Vector2(x, min.Y + ((contentHeight - iconSize.Y) / 2f)), textColor, icon);
            }
            drawList.AddText(new Vector2(x + iconWidth, min.Y + ((contentHeight - labelSize.Y) / 2f)), textColor, label);

            if (isActive || hovered)
            {
                var lineColor = isActive ? UiSharedService.AccentColor : UiSharedService.ThemeBorder;
                drawList.AddRectFilled(new Vector2(min.X + inset, min.Y + contentHeight),
                    new Vector2(min.X + tabWidth - inset, min.Y + height), ImGui.GetColorU32(lineColor), underline);
            }
        }

        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(width, height));
    }

    // Onglets de même largeur tant que tout tient ; sinon chacun prend la place de son texte, puis les icônes disparaissent.
    private static float[] MeasureTabs(string[] labels, FontAwesomeIcon[] icons, float width, float gap, float inset, out bool showIcons)
    {
        var texts = labels.Select(label => ImGui.CalcTextSize(label).X + inset * 2f).ToArray();
        var full = texts.Select((text, i) => text + IconSize(icons[i]).X + gap).ToArray();
        float even = width / labels.Length;
        showIcons = full.Max() <= even || full.Sum() <= width;
        if (full.Max() <= even) return Enumerable.Repeat(even, labels.Length).ToArray();

        var natural = showIcons ? full : texts;
        float spare = (width - natural.Sum()) / labels.Length;
        return spare >= 0f ? natural.Select(w => w + spare).ToArray() : natural.Select(w => w * width / natural.Sum()).ToArray();
    }

    private static Vector2 IconSize(FontAwesomeIcon icon)
    {
        using var font = ImRaii.PushFont(UiBuilder.IconFont);
        return ImGui.CalcTextSize(icon.ToIconString());
    }
}
