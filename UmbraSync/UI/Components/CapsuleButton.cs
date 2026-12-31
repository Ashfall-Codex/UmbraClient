using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace UmbraSync.UI.Components;

public enum CapsuleButtonRole
{
    Normal,
    Confirm,
    Warning,
    Destructive,
    Blocking,
    Suggestion,
}

public static class CapsuleButton
{
    private const float VisualHeight = 28f;
    private const float MinimumHitSize = 44f;
    private const float HorizontalPadding = 12f;
    private const float VerticalPadding = 4f;
    private const float IconSpacing = 6f;
    private const float PressedLabelOpacity = 0.7f;

    public static float HitRegionHeight => MathF.Max(MinimumHitSize * ImGuiHelpers.GlobalScale, CapsuleHeight());

    public static float MeasureWidth(string label, FontAwesomeIcon? icon = null)
    {
        float scale = ImGuiHelpers.GlobalScale;
        string visibleLabel = VisibleLabel(label);
        float content = ImGui.CalcTextSize(visibleLabel).X;
        if (icon is { } symbol) content += IconSize(symbol).X + SpacingFor(visibleLabel);
        return MathF.Max(MinimumHitSize * scale, content + HorizontalPadding * scale * 2f);
    }

    public static string Truncate(string label, FontAwesomeIcon icon, float maxWidth)
    {
        float scale = ImGuiHelpers.GlobalScale;
        return UiSharedService.TruncateToWidth(label, maxWidth - HorizontalPadding * scale * 2f - IconSize(icon).X - IconSpacing * scale);
    }

    public static bool Draw(string label, FontAwesomeIcon? icon = null, CapsuleButtonRole role = CapsuleButtonRole.Normal)
        => DrawCore(label, icon, role, HitRegionHeight, CapsuleHeight());

    public static bool DrawInline(string label, FontAwesomeIcon? icon = null, CapsuleButtonRole role = CapsuleButtonRole.Normal)
        => DrawCore(label, icon, role, ImGui.GetFrameHeight(), ImGui.GetFrameHeight());

    public static void ContinueRow(float nextWidth)
    {
        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < nextWidth) ImGui.NewLine();
    }

    private static bool DrawCore(string label, FontAwesomeIcon? icon, CapsuleButtonRole role, float hitHeight, float capsuleHeight)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float width = MeasureWidth(label, icon);
        string visibleLabel = VisibleLabel(label);

        var origin = ImGui.GetCursorScreenPos();
        bool clicked = ImGui.InvisibleButton(label, new Vector2(width, hitHeight));
        bool hovered = ImGui.IsItemHovered();
        bool pressed = hovered && ImGui.IsItemActive();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        bool isSuggestion = role is CapsuleButtonRole.Suggestion;
        Vector4 fill;
        if (pressed) fill = UiSharedService.ThemeCapsulePressed;
        else if (hovered) fill = UiSharedService.ThemeCapsuleHovered;
        else fill = isSuggestion ? UiSharedService.ThemeFrameBg : UiSharedService.ThemeCapsule;
        var labelColor = role switch
        {
            CapsuleButtonRole.Confirm => UiSharedService.ThemeSuccess,
            CapsuleButtonRole.Destructive => UiSharedService.ThemeDestructive,
            CapsuleButtonRole.Blocking => UiSharedService.ThemeBlocking,
            CapsuleButtonRole.Warning => ImGuiColors.DalamudYellow,
            CapsuleButtonRole.Suggestion when !hovered => UiSharedService.ThemeNavText,
            _ => UiSharedService.ThemeCapsuleLabel,
        };
        if (pressed) labelColor.W *= PressedLabelOpacity;

        var min = new Vector2(origin.X, MathF.Round(origin.Y + (hitHeight - capsuleHeight) / 2f));
        var max = min + new Vector2(width, capsuleHeight);
        float radius = capsuleHeight / 2f;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(fill), radius);
        if (hovered || !isSuggestion)
        {
            var border = hovered ? UiSharedService.ThemeCapsuleBorderHovered : UiSharedService.ThemeCapsuleBorder;
            drawList.AddRect(min, max, ImGui.GetColorU32(border), radius, ImDrawFlags.None, scale);
        }

        var textSize = ImGui.CalcTextSize(visibleLabel);
        float contentWidth = textSize.X;
        if (icon is { } measured) contentWidth += IconSize(measured).X + SpacingFor(visibleLabel);
        float x = MathF.Round(min.X + (width - contentWidth) / 2f);
        uint color = ImGui.GetColorU32(labelColor);

        if (icon is { } symbol)
        {
            var iconSize = IconSize(symbol);
            using (ImRaii.PushFont(UiBuilder.IconFont))
                drawList.AddText(new Vector2(x, MathF.Round(min.Y + (capsuleHeight - iconSize.Y) / 2f)), color, symbol.ToIconString());
            x += iconSize.X + IconSpacing * scale;
        }

        drawList.AddText(new Vector2(x, MathF.Round(min.Y + (capsuleHeight - textSize.Y) / 2f)), color, visibleLabel);
        return clicked;
    }

    private static string VisibleLabel(string label)
    {
        int suffix = label.IndexOf("##", StringComparison.Ordinal);
        return suffix < 0 ? label : label[..suffix];
    }

    private static float SpacingFor(string visibleLabel) => visibleLabel.Length == 0 ? 0f : IconSpacing * ImGuiHelpers.GlobalScale;

    private static float CapsuleHeight()
        => MathF.Max(VisualHeight * ImGuiHelpers.GlobalScale, ImGui.GetTextLineHeight() + VerticalPadding * ImGuiHelpers.GlobalScale * 2f);

    private static Vector2 IconSize(FontAwesomeIcon icon)
    {
        using var font = ImRaii.PushFont(UiBuilder.IconFont);
        return ImGui.CalcTextSize(icon.ToIconString());
    }
}
