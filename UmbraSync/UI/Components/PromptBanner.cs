using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using System.Runtime.InteropServices;

namespace UmbraSync.UI.Components;

[StructLayout(LayoutKind.Auto)]
public readonly record struct PromptBannerContent(FontAwesomeIcon Icon, string Title, string Detail, string Footer);

public static class PromptBanner
{
    private const float ScreenHeightRatio = 0.6f;
    private const float Width = 420f;
    private const float Padding = 14f;
    private const float IconRadius = 18f;
    private const float IconSpacing = 12f;
    private const float LineSpacing = 5f;
    private const float ButtonSpacing = 4f;
    private const float BodySpacing = 8f;

    public static float ContentWidth => (Width - Padding * 2f - IconRadius * 2f - IconSpacing) * ImGuiHelpers.GlobalScale;

    public static float MeasureFooter(PromptBannerContent content)
        => content.Footer.Length > 0 ? ImGui.CalcTextSize(content.Footer).X + IconSpacing * ImGuiHelpers.GlobalScale : 0f;

    public static Vector2 Measure(float bodyHeight = 0f)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float middle = bodyHeight > 0f ? bodyHeight + BodySpacing * 2f * scale : ButtonSpacing * scale;
        return new Vector2(Width * scale, Padding * 2f * scale + HeadHeight() + middle + ImGui.GetFrameHeight());
    }

    public static Vector2 TopCenterOf(BannerSlots slots, BannerLane lane, float height)
    {
        var viewport = ImGui.GetMainViewport();
        var column = new BannerColumn(viewport.Pos.Y + viewport.Size.Y * ScreenHeightRatio, viewport.Pos.Y + viewport.Size.Y,
            ActivityBanner.Spacing * ImGuiHelpers.GlobalScale, viewport.Pos.Y);
        return new Vector2(viewport.GetCenter().X, slots.Place(lane, ImGui.GetFrameCount(), height, column));
    }

    public static Vector2 BodyTopLeft()
    {
        float scale = ImGuiHelpers.GlobalScale;
        var start = ImGui.GetWindowPos();
        return new Vector2(MathF.Round(start.X + (Padding + IconRadius * 2f + IconSpacing) * scale), MathF.Round(start.Y + (Padding + BodySpacing) * scale + HeadHeight()));
    }

    public static Vector2 Draw(PromptBannerContent content, float buttonsWidth, float opacity, bool hasBody = false)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float padding = Padding * scale;
        float iconRadius = IconRadius * scale;
        var start = ImGui.GetWindowPos();
        var end = start + ImGui.GetWindowSize();
        float right = end.X - padding;

        var drawList = ImGui.GetWindowDrawList();
        drawList.PushClipRect(start, end, false);
        float rounding = UiSharedService.RadiusWindow * scale;
        var inset = new Vector2(scale / 2f);
        drawList.AddRectFilled(start + inset, end - inset, ImGui.GetColorU32(UiSharedService.WithAlpha(UiSharedService.ThemeCapsule, 0.92f)), rounding);
        drawList.AddRect(start + inset, end - inset, ImGui.GetColorU32(UiSharedService.ThemeCapsuleBorder), rounding, ImDrawFlags.RoundCornersAll, scale);
        float iconY = hasBody ? start.Y + padding + MathF.Max(HeadHeight() / 2f, iconRadius) : (start.Y + end.Y) / 2f;
        ActivityBanner.DrawIcon(drawList, new Vector2(start.X + padding + iconRadius, iconY), iconRadius,
            content.Icon, UiSharedService.ThemeAccentSoft, UiSharedService.AccentColor, opacity);

        float textX = MathF.Round(start.X + padding + iconRadius * 2f + IconSpacing * scale);
        float textY = MathF.Round(start.Y + padding);
        float buttonsTop = MathF.Round(end.Y - padding - ImGui.GetFrameHeight());
        float footerRight = right - buttonsWidth - IconSpacing * scale;
        string title = UiSharedService.TruncateToWidth(content.Title, right - textX);
        string detail = UiSharedService.TruncateToWidth(content.Detail, right - textX);
        string footer = UiSharedService.TruncateToWidth(content.Footer, footerRight - textX);
        uint detailColor = ImGui.GetColorU32(UiSharedService.ThemeNavText);
        drawList.AddText(new Vector2(textX, textY), ImGui.GetColorU32(UiSharedService.ThemeCapsuleLabel), title);
        drawList.AddText(new Vector2(textX, MathF.Round(textY + HeadHeight() - ImGui.GetTextLineHeight())), detailColor, detail);
        if (footer.Length > 0)
            drawList.AddText(new Vector2(textX, MathF.Round(buttonsTop + ImGui.GetStyle().FramePadding.Y)), detailColor, footer);
        drawList.PopClipRect();

        bool isTruncated = title.Length != content.Title.Length || detail.Length != content.Detail.Length || footer.Length != content.Footer.Length;
        if (isTruncated && (ImGui.IsMouseHoveringRect(new Vector2(textX, textY), new Vector2(right, textY + HeadHeight()))
            || ImGui.IsMouseHoveringRect(new Vector2(textX, buttonsTop), new Vector2(footerRight, end.Y - padding))))
        {
            using var tooltip = ImRaii.Tooltip();
            using var wrap = ImRaii.TextWrapPos(ImGui.GetFontSize() * 35f);
            ImGui.TextUnformatted(string.Join("\n", new[] { content.Title, content.Detail, content.Footer }.Where(text => text.Length > 0)));
        }

        return new Vector2(right, buttonsTop);
    }

    private static float HeadHeight() => ImGui.GetTextLineHeight() * 2f + LineSpacing * ImGuiHelpers.GlobalScale;
}
