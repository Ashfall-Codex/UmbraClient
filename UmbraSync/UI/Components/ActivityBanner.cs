using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace UmbraSync.UI.Components;

[StructLayout(LayoutKind.Auto)]
public readonly record struct ActivityBannerContent(FontAwesomeIcon Icon, string Title, string Detail, float? Fraction, int Stage = 0, bool Completed = false);

public sealed class ActivityBanner
{
    public const float Spacing = 8f;

    private const float MinimumWidth = 420f;
    private const float Padding = 14f;
    private const float IconRadius = 18f;
    private const float IconSpacing = 12f;
    private const float LineSpacing = 3f;
    private const float BarSpacing = 10f;
    private const float BarHeight = 5f;
    private const float SlideDistance = 6f;
    private const float FadeInSeconds = 0.18f;
    private const float FadeOutSeconds = 0.35f;
    private const float CompletedHoldSeconds = 1.8f;
    private const float GapHoldSeconds = 0.3f;
    private const float SegmentWidth = 0.25f;
    private const float EasingRate = 8f;

    private ActivityBannerContent _shown;
    private float _fill;
    private float _barStart;
    private float _barEnd;
    private float _sweep;
    private float _hold;
    private float _width;

    public float Opacity { get; private set; }

    public void Hide()
    {
        Opacity = 0f;
        _hold = 0f;
    }

    public void Update(ActivityBannerContent? content, float elapsed)
    {
        bool appearing = Opacity <= 0f;
        if (content is { } current)
        {
            if (appearing) _width = 0f;
            if (appearing || current.Stage != _shown.Stage) _fill = 0f;
            _shown = current;
            _hold = current.Completed ? CompletedHoldSeconds : GapHoldSeconds;
            Opacity = MathF.Min(1f, Opacity + elapsed / FadeInSeconds);
        }
        else if (_hold > 0f)
        {
            _hold -= elapsed;
            Opacity = MathF.Min(1f, Opacity + elapsed / FadeInSeconds);
        }
        else
        {
            Opacity = MathF.Max(0f, Opacity - elapsed / FadeOutSeconds);
        }

        float target = _shown.Fraction ?? 0f;
        float easing = 1f - MathF.Exp(-EasingRate * elapsed);
        _fill += (target - _fill) * easing;
        if (MathF.Abs(target - _fill) < 0.002f) _fill = target;
        MoveBar(appearing, easing, elapsed);
    }

    private void MoveBar(bool appearing, float easing, float elapsed)
    {
        if (appearing) _sweep = 0f;
        float start = 0f;
        float end = _shown.Fraction ?? 0f;
        if (end <= 0f)
        {
            _sweep += elapsed;
            start = (0.5f - MathF.Cos(_sweep * 2.2f) * 0.5f) * (1f - SegmentWidth);
            end = start + SegmentWidth;
        }

        float ratio = appearing ? 1f : easing;
        _barStart += (start - _barStart) * ratio;
        _barEnd += (end - _barEnd) * ratio;
    }

    public void DrawInline()
    {
        if (Opacity <= 0f) return;

        float width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorScreenPos();
        float height = Draw(ImGui.GetWindowDrawList(), start with { X = start.X + width / 2f }, width);
        ImGui.Dummy(new Vector2(width, height));
    }

    public void DrawOverlay(string id)
    {
        if (Opacity <= 0f) return;

        var windowPos = ImGui.GetWindowPos();
        float left = ImGui.GetWindowContentRegionMin().X;
        var size = new Vector2(ImGui.GetWindowContentRegionMax().X - left, MeasureHeight() + SlideDistance * ImGuiHelpers.GlobalScale);
        ImGui.SetCursorScreenPos(new Vector2(windowPos.X + left, windowPos.Y + ImGui.GetWindowHeight() - size.Y));

        using var background = ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero);
        using var layer = ImRaii.Child(id, size, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!layer) return;
        var start = ImGui.GetWindowPos();
        Draw(ImGui.GetWindowDrawList(), start with { X = start.X + size.X / 2f }, size.X);
    }

    public void ReserveOverlaySpace()
    {
        if (Opacity > 0f && ImGui.GetScrollMaxY() > 0f) ImGui.Dummy(new Vector2(1f, (MeasureHeight() + Spacing * ImGuiHelpers.GlobalScale) * Opacity));
    }

    private static float MeasureHeight()
    {
        float scale = ImGuiHelpers.GlobalScale;
        float headHeight = MathF.Max(ImGui.GetTextLineHeight() * 2f + LineSpacing * scale, IconRadius * scale * 2f);
        return Padding * scale * 2f + headHeight + (BarSpacing + BarHeight) * scale;
    }

    public float Draw(ImDrawListPtr drawList, Vector2 topCenter, float? availableWidth = null)
    {
        if (Opacity <= 0f) return 0f;

        float scale = ImGuiHelpers.GlobalScale;
        float padding = Padding * scale;
        float iconRadius = IconRadius * scale;
        float textOffset = padding + iconRadius * 2f + IconSpacing * scale;
        float lineHeight = ImGui.GetTextLineHeight();
        float textHeight = lineHeight * 2f + LineSpacing * scale;
        float headHeight = MathF.Max(textHeight, iconRadius * 2f);
        float barHeight = BarHeight * scale;

        var percent = _shown.Fraction is > 0f
            ? string.Create(CultureInfo.CurrentCulture, $"{MathF.Floor(_fill * 100f):0} %")
            : string.Empty;
        float titleRow = ImGui.CalcTextSize(_shown.Title).X + 24f * scale + ImGui.CalcTextSize("100 %").X;
        float textWidth = MathF.Max(titleRow, ImGui.CalcTextSize(_shown.Detail).X);
        _width = availableWidth ?? MathF.Max(MathF.Max(MinimumWidth * scale, _width), textOffset + textWidth + padding);
        float height = MeasureHeight();

        var start = new Vector2(
            MathF.Round(topCenter.X - _width / 2f),
            MathF.Round(topCenter.Y + (1f - Opacity) * SlideDistance * scale));
        var end = start + new Vector2(_width, height);
        float rounding = UiSharedService.RadiusWindow * scale;

        drawList.AddRectFilled(start, end, Fade(UiSharedService.WithAlpha(UiSharedService.ThemeCapsule, availableWidth == null ? 0.92f : 1f)), rounding);
        drawList.AddRect(start, end, Fade(UiSharedService.ThemeCapsuleBorder), rounding, ImDrawFlags.RoundCornersAll, scale);

        DrawIcon(drawList, new Vector2(start.X + padding + iconRadius, start.Y + padding + headHeight / 2f), iconRadius,
            _shown.Completed ? FontAwesomeIcon.Check : _shown.Icon,
            _shown.Completed ? UiSharedService.ThemeSuccess : UiSharedService.ThemeAccentSoft,
            _shown.Completed ? UiSharedService.ThemeSuccess : UiSharedService.AccentColor, Opacity);

        var textStart = new Vector2(MathF.Round(start.X + textOffset), MathF.Round(start.Y + padding + (headHeight - textHeight) / 2f));
        float right = end.X - padding;
        string title = _shown.Title;
        string detail = _shown.Detail;
        if (availableWidth != null)
        {
            title = UiSharedService.TruncateToWidth(title, right - textStart.X - 24f * scale - ImGui.CalcTextSize("100 %").X);
            detail = UiSharedService.TruncateToWidth(detail, right - textStart.X);
        }
        drawList.PushClipRect(start, end with { X = right }, true);
        drawList.AddText(textStart, Fade(UiSharedService.ThemeCapsuleLabel), title);
        drawList.AddText(textStart with { Y = MathF.Round(textStart.Y + lineHeight + LineSpacing * scale) },
            Fade(UiSharedService.ThemeNavText), detail);
        drawList.PopClipRect();
        if (percent.Length > 0)
        {
            drawList.AddText(textStart with { X = MathF.Round(right - ImGui.CalcTextSize(percent).X) },
                Fade(UiSharedService.ThemeNavText), percent);
        }

        DrawTrack(drawList, new Vector2(start.X + padding, end.Y - padding - barHeight), new Vector2(right, end.Y - padding), _barStart, _barEnd, Opacity);
        return (height + Spacing * scale) * Opacity;
    }

    public static void DrawIcon(ImDrawListPtr drawList, Vector2 center, float radius, FontAwesomeIcon symbol, Vector4 color, Vector4 background, float opacity)
    {
        using var font = ImRaii.PushFont(UiBuilder.IconFont);
        var icon = symbol.ToIconString();
        var iconCenter = GlyphCenter(icon);
        var iconStart = new Vector2(MathF.Round(center.X - iconCenter.X), MathF.Round(center.Y - iconCenter.Y));
        drawList.AddCircleFilled(iconStart + iconCenter, radius, UiSharedService.Color(background with { W = 0.22f * opacity }), 32);
        drawList.AddText(iconStart, UiSharedService.Color(color with { W = color.W * opacity }), icon);
    }

    private static unsafe Vector2 GlyphCenter(string icon)
    {
        var font = ImGui.GetFont();
        var glyph = font.FindGlyphNoFallback(icon[0]);
        if (glyph == null || font.FontSize <= 0f) return ImGui.CalcTextSize(icon) / 2f;
        return new Vector2(glyph->X0 + glyph->X1, glyph->Y0 + glyph->Y1) / 2f * (ImGui.GetFontSize() / font.FontSize);
    }

    public static void DrawTrack(ImDrawListPtr drawList, Vector2 start, Vector2 end, float from, float to, float opacity)
    {
        float width = end.X - start.X;
        float rounding = (end.Y - start.Y) / 2f;
        var track = UiSharedService.WithAlpha(UiSharedService.ThemeFrameBgActive, 0.6f * opacity);
        drawList.AddRectFilled(start, end, UiSharedService.Color(track), rounding);

        var fill = UiSharedService.ThemeCheckMark;
        float left = start.X + from * width;
        float right = MathF.Min(MathF.Max(start.X + to * width, left + rounding * 2f), end.X);
        drawList.AddRectFilled(start with { X = left }, end with { X = right }, UiSharedService.Color(fill with { W = fill.W * opacity }), rounding);
    }

    private uint Fade(Vector4 color) => UiSharedService.Color(color with { W = color.W * Opacity });
}
