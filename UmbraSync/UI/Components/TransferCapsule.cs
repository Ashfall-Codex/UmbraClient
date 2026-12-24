using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Globalization;
using System.Numerics;

namespace UmbraSync.UI.Components;

public sealed class TransferCapsule
{
    private const float HorizontalPadding = 12f;
    private const float VerticalPadding = 6f;
    private const float IconSpacing = 7f;
    private const float PercentSpacing = 14f;
    private const float BarSpacing = 4f;
    private const float BarHeight = 4f;
    private const float FadeInSeconds = 0.18f;
    private const float FadeOutSeconds = 0.35f;
    private const float EasingRate = 8f;
    private const float SegmentWidth = 0.25f;
    private const float CompactWidth = 120f;
    private const float CompactHeight = 4f;
    private const float CompactFadeSeconds = 0.25f;

    private Vector2 _center;
    private string _text = string.Empty;
    private float? _fraction;
    private float _fill;
    private float _sweep;
    private float _width;
    private float _compactness;
    private float _layerOpacity;

    public float Opacity { get; private set; }

    public void Show(Vector2 center, float? fraction, string text, bool compact, float elapsed)
    {
        float step = Opacity <= 0f ? 1f : elapsed / CompactFadeSeconds;
        _compactness = Math.Clamp(_compactness + (compact ? step : -step), 0f, 1f);
        _center = center;
        _fraction = fraction;
        _text = text;
        MoveFill(elapsed);
        Opacity = MathF.Min(1f, Opacity + elapsed / FadeInSeconds);
    }

    public void FadeOut(float elapsed)
    {
        MoveFill(elapsed);
        if (_fraction >= 1f && _fill < 1f) return;
        Opacity = MathF.Max(0f, Opacity - elapsed / FadeOutSeconds);
    }

    private void MoveFill(float elapsed)
    {
        float target = _fraction ?? 0f;
        _sweep += elapsed;
        _fill += (target - _fill) * (1f - MathF.Exp(-EasingRate * elapsed));
        if (MathF.Abs(target - _fill) < 0.005f) _fill = target;
    }

    public void Draw(ImDrawListPtr drawList, float minimumWidth, float minimumHeight)
    {
        if (Opacity <= 0f) return;

        _layerOpacity = Opacity * (1f - _compactness);
        if (_layerOpacity > 0f) DrawFull(drawList, minimumWidth, minimumHeight);

        _layerOpacity = Opacity * _compactness;
        if (_layerOpacity > 0f) DrawCompact(drawList);
    }

    private void DrawCompact(ImDrawListPtr drawList)
    {
        float scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(MathF.Round(CompactWidth * scale), MathF.Max(2f, MathF.Round(CompactHeight * scale)));
        var start = new Vector2(MathF.Round(_center.X - size.X / 2f), MathF.Round(_center.Y - size.Y / 2f));
        var end = start + size;
        var edge = new Vector2(scale);
        drawList.AddRectFilled(start - edge, end + edge, Fade(UiSharedService.ThemeCapsule), size.Y / 2f + scale);
        DrawProgress(drawList, start, end);
    }

    private void DrawProgress(ImDrawListPtr drawList, Vector2 start, Vector2 end)
    {
        float from = _fraction == null ? (0.5f - MathF.Cos(_sweep * 2.2f) * 0.5f) * (1f - SegmentWidth) : 0f;
        float to = _fraction == null ? from + SegmentWidth : _fill;
        ActivityBanner.DrawTrack(drawList, start, end, from, to, _layerOpacity);
    }

    private void DrawFull(ImDrawListPtr drawList, float minimumWidth, float minimumHeight)
    {
        float scale = ImGuiHelpers.GlobalScale;
        bool withText = _text.Length > 0;
        float barHeight = BarHeight * scale;
        float lineHeight = withText ? ImGui.GetTextLineHeight() : 0f;
        float contentHeight = withText ? lineHeight + BarSpacing * scale + barHeight : barHeight;
        float height = MathF.Max(minimumHeight, contentHeight + VerticalPadding * 2f * scale);
        float padding = HorizontalPadding * scale;

        var icon = (_fraction >= 1f ? FontAwesomeIcon.Check : FontAwesomeIcon.ArrowDown).ToIconString();
        float iconWidth;
        using (ImRaii.PushFont(UiBuilder.IconFont)) iconWidth = ImGui.CalcTextSize(icon).X;
        float textWidth = withText
            ? iconWidth + (IconSpacing + PercentSpacing) * scale + ImGui.CalcTextSize(_text).X + ImGui.CalcTextSize("100 %").X
            : 0f;
        _width = MathF.Max(MathF.Max(minimumWidth, _width), textWidth + padding * 2f);

        var start = new Vector2(MathF.Round(_center.X - _width / 2f), MathF.Round(_center.Y - height / 2f));
        var end = start + new Vector2(MathF.Round(_width), MathF.Round(height));
        float rounding = MathF.Min(height / 2f, UiSharedService.RadiusWindow * scale);
        drawList.AddRectFilled(start, end, Fade(UiSharedService.ThemeCapsule), rounding);
        drawList.AddRect(start, end, Fade(UiSharedService.ThemeCapsuleBorder), rounding, ImDrawFlags.RoundCornersAll, scale);

        float left = start.X + padding;
        float right = end.X - padding;
        float top = MathF.Round(start.Y + (height - contentHeight) / 2f);
        if (withText)
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                var iconTop = MathF.Round(top + (lineHeight - ImGui.CalcTextSize(icon).Y) / 2f);
                drawList.AddText(new Vector2(left, iconTop),
                    Fade(_fraction >= 1f ? UiSharedService.ThemeSuccess : UiSharedService.ThemeAccentSoft), icon);
            }

            drawList.AddText(new Vector2(MathF.Round(left + iconWidth + IconSpacing * scale), top), Fade(UiSharedService.ThemeCapsuleLabel), _text);
            if (_fraction != null)
            {
                var percent = string.Create(CultureInfo.CurrentCulture, $"{MathF.Floor(_fill * 100f):0} %");
                drawList.AddText(new Vector2(MathF.Round(right - ImGui.CalcTextSize(percent).X), top), Fade(UiSharedService.ThemeNavText), percent);
            }
        }

        float barTop = top + contentHeight - barHeight;
        DrawProgress(drawList, new Vector2(left, barTop), new Vector2(right, barTop + barHeight));
    }

    private uint Fade(Vector4 color) => UiSharedService.Color(color with { W = color.W * _layerOpacity });
}
