using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using UmbraSync.Localization;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private const string PlaceRowMenuPopupId = "##placeRowMenu";
    private const float PlaceRowTitleMinWidth = 90f;

    private enum PlaceRowAction
    {
        None,
        Open,
        Toggle,
        Button,
    }

    private sealed record PlaceRow(FontAwesomeIcon Icon, string Title, string Subtitle)
    {
        public bool Openable { get; init; }
        public bool Muted { get; init; }
        public bool Divided { get; init; }
        public bool Checked { get; init; }
        public bool HideChevron { get; init; }
        public string? Tooltip { get; init; }
        public string Detail { get; init; } = string.Empty;
        public Vector4? SubtitleColor { get; init; }
        public bool? Switch { get; init; }
        public string? SwitchTooltip { get; init; }
        public string? Badge { get; init; }
        public string? Button { get; init; }
        public bool ButtonDisabled { get; init; }
        public CapsuleButtonRole ButtonRole { get; init; }
        public string? ButtonTooltip { get; init; }
        public Action? Menu { get; init; }
    }

    private Vector2 _plainCardStart;
    private float _plainCardWidth;

    private void BeginPlainCard()
    {
        UiSharedService.EndSectionCard();
        var drawList = ImGui.GetWindowDrawList();
        _plainCardStart = ImGui.GetCursorScreenPos();
        _plainCardWidth = ImGui.GetContentRegionAvail().X;
        drawList.ChannelsSplit(2);
        drawList.ChannelsSetCurrent(1);
        ImGuiHelpers.ScaledDummy(1f);
    }

    private void EndPlainCard()
    {
        float scale = ImGuiHelpers.GlobalScale;
        ImGuiHelpers.ScaledDummy(1f);
        var drawList = ImGui.GetWindowDrawList();
        var max = new Vector2(_plainCardStart.X + _plainCardWidth, ImGui.GetCursorScreenPos().Y);
        drawList.ChannelsSetCurrent(0);
        drawList.AddRectFilled(_plainCardStart, max, ImGui.GetColorU32(UiSharedService.ThemeCardBg), UiSharedService.RadiusCard * scale);
        drawList.AddRect(_plainCardStart, max, ImGui.GetColorU32(UiSharedService.ThemeCardBorder), UiSharedService.RadiusCard * scale);
        drawList.ChannelsMerge();
        ImGuiHelpers.ScaledDummy(6f);
    }

    private static bool DrawPlaceBack(string label)
    {
        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        float width = ImGui.GetContentRegionAvail().X * 0.8f;
        bool clicked = CapsuleButton.DrawInline(UiSharedService.TruncateToWidth(label, width) + "##placeBack", FontAwesomeIcon.ChevronLeft);
        ImGuiHelpers.ScaledDummy(4f);
        return clicked;
    }

    private static void DrawPlaceSubheading(string title, string? subtitle)
    {
        using var indent = ImRaii.PushIndent(HubPagePadding * ImGuiHelpers.GlobalScale, false);
        ImGui.TextUnformatted(title);
        if (!string.IsNullOrEmpty(subtitle)) UiSharedService.ColorTextWrapped(subtitle, ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(4f);
    }

    private PlaceRowAction DrawPlaceRow(string id, PlaceRow row)
    {
        using var rowId = ImRaii.PushId(id);
        float scale = ImGuiHelpers.GlobalScale;
        float pad = LibraryRowPadding * scale;
        float iconSize = LibraryRowIconSize * scale;
        float lineHeight = ImGui.GetTextLineHeight();
        float smallSize = ImGui.GetFontSize() * UiSharedService.ContentFontScale;
        float smallLine = 2f * scale + smallSize;
        int smallLines = (row.Subtitle.Length > 0 ? 1 : 0) + (row.Detail.Length > 0 ? 1 : 0);
        float textBlock = lineHeight + smallLines * smallLine;
        float height = MathF.Round(MathF.Max(iconSize, lineHeight + Math.Max(1, smallLines) * smallLine) + pad * 2f);
        float width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorPos();
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(width, height);
        var drawList = ImGui.GetWindowDrawList();

        var action = PlaceRowAction.None;
        bool hovered = false;
        if (row.Openable)
        {
            if (ImGui.InvisibleButton("##open", new Vector2(width, height))) action = PlaceRowAction.Open;
            hovered = ImGui.IsItemHovered();
            ImGui.SetItemAllowOverlap();
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        if (hovered || ImGui.IsPopupOpen(PlaceRowMenuPopupId))
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeFrameBgHovered with { W = 0.45f }), UiSharedService.RadiusCard * scale);

        var trailing = DrawPlaceRowTrailing(row, start, width, height, out float controlsLeft, out float controlsRight);
        if (trailing != PlaceRowAction.None) action = trailing;
        float mouseX = ImGui.GetMousePos().X - min.X;
        if (action == PlaceRowAction.Open && mouseX >= controlsLeft && mouseX <= controlsRight) action = PlaceRowAction.None;

        DrawPlaceRowIcon(row, min + new Vector2(pad, (height - iconSize) / 2f), iconSize);
        float textX = pad + iconSize + 10f * scale;
        float textWidth = MathF.Max(20f * scale, controlsLeft - textX - pad);
        string title = UiSharedService.TruncateToWidth(row.Title, textWidth);
        string subtitle = UiSharedService.TruncateToWidth(row.Subtitle, textWidth / UiSharedService.ContentFontScale);
        string detail = UiSharedService.TruncateToWidth(row.Detail, textWidth / UiSharedService.ContentFontScale);
        var textMin = new Vector2(min.X + textX, MathF.Round(min.Y + (height - textBlock) / 2f));
        drawList.AddText(textMin, ImGui.GetColorU32(ImGuiCol.Text), title);
        if (subtitle.Length > 0)
            drawList.AddText(ImGui.GetFont(), smallSize, textMin + new Vector2(0f, lineHeight + 2f * scale),
                ImGui.GetColorU32(row.SubtitleColor ?? ImGuiColors.DalamudGrey), subtitle);
        if (detail.Length > 0)
            drawList.AddText(ImGui.GetFont(), smallSize, textMin + new Vector2(0f, textBlock - smallSize), ImGui.GetColorU32(ImGuiColors.DalamudGrey), detail);
        if (row.Divided)
            drawList.AddLine(new Vector2(textMin.X, max.Y + scale), new Vector2(max.X - pad, max.Y + scale), ImGui.GetColorU32(UiSharedService.ThemeSeparator), scale);

        ImGui.SetCursorPos(start);
        ImGui.Dummy(new Vector2(width, height));
        bool truncated = title.Length != row.Title.Length || subtitle.Length != row.Subtitle.Length || detail.Length != row.Detail.Length;
        if ((truncated || row.Tooltip != null) && mouseX < controlsLeft)
        {
            string full = truncated ? string.Join("\n", new[] { row.Title, row.Subtitle, row.Detail }.Where(t => t.Length > 0)) : string.Empty;
            string tooltip = row.Tooltip == null ? full : full.Length > 0 ? full + "\n" + row.Tooltip : row.Tooltip;
            UiSharedService.AttachToolTip(tooltip);
        }
        ImGui.SetCursorPosY(start.Y + height + LibraryRowGap * scale);
        return action;
    }

    private void DrawPlaceRowIcon(PlaceRow row, Vector2 min, float size)
    {
        var color = row.Muted ? ImGuiColors.DalamudGrey : UiSharedService.ThemeAccentSoft;
        var glyph = UiSharedService.GetIconSize(row.Icon);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, min + new Vector2(size, size), ImGui.GetColorU32(color with { W = 0.18f }), UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale);
        DrawPlaceGlyph(row.Icon, min + (new Vector2(size, size) - glyph) / 2f, color);
    }

    private void DrawPlaceGlyph(FontAwesomeIcon icon, Vector2 position, Vector4 color)
    {
        using var font = _uiSharedService.IconFont.Push();
        ImGui.GetWindowDrawList().AddText(new Vector2(MathF.Round(position.X), MathF.Round(position.Y)), ImGui.GetColorU32(color), icon.ToIconString());
    }

    private PlaceRowAction DrawPlaceRowTrailing(PlaceRow row, Vector2 start, float width, float height, out float left, out float right)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float gap = 10f * scale;
        float textX = (LibraryRowPadding + LibraryRowIconSize + 10f + PlaceRowTitleMinWidth) * scale;
        float controlY = start.Y + (height - ImGui.GetFrameHeight()) / 2f;
        var origin = ImGui.GetWindowPos() - new Vector2(ImGui.GetScrollX(), ImGui.GetScrollY());
        var action = PlaceRowAction.None;
        left = width - LibraryRowPadding * scale;

        if (row.Checked || row is { Openable: true, HideChevron: false })
        {
            var icon = row.Checked ? FontAwesomeIcon.Check : FontAwesomeIcon.ChevronRight;
            var glyph = UiSharedService.GetIconSize(icon);
            left -= glyph.X;
            DrawPlaceGlyph(icon, origin + start + new Vector2(left, (height - glyph.Y) / 2f), row.Checked ? UiSharedService.AccentColor : ImGuiColors.DalamudGrey);
            left -= gap;
        }
        right = left;

        if (row.Menu != null)
        {
            left -= _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisH).X;
            ImGui.SetCursorPos(new Vector2(start.X + left, controlY));
            if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisH)) ImGui.OpenPopup(PlaceRowMenuPopupId);
            UiSharedService.AttachToolTip(Loc.Get("Places.Ui.More"));
            DrawPlaceRowMenu(row.Menu);
            left -= gap;
        }

        if (row.Switch is { } value)
        {
            left -= ToggleSwitch.MeasureWidth("##switch");
            ImGui.SetCursorPos(new Vector2(start.X + left, controlY));
            if (ToggleSwitch.Draw("##switch", ref value)) action = PlaceRowAction.Toggle;
            if (row.SwitchTooltip != null) UiSharedService.AttachToolTip(row.SwitchTooltip);
            left -= gap;
        }

        if (row.Button != null)
        {
            left -= CapsuleButton.MeasureWidth(row.Button);
            ImGui.SetCursorPos(new Vector2(start.X + left, controlY));
            using (ImRaii.Disabled(row.ButtonDisabled))
            {
                if (CapsuleButton.DrawInline(row.Button, role: row.ButtonRole) && !row.ButtonDisabled) action = PlaceRowAction.Button;
            }
            if (row.ButtonTooltip != null) UiSharedService.AttachToolTip(row.ButtonTooltip);
            left -= gap;
        }

        if (row.Badge != null)
        {
            float badge = ImGui.CalcTextSize(row.Badge).X;
            if (left - badge >= textX)
            {
                left -= badge;
                ImGui.GetWindowDrawList().AddText(origin + start + new Vector2(left, (height - ImGui.GetTextLineHeight()) / 2f),
                    ImGui.GetColorU32(UiSharedService.ThemeAccentSoft), row.Badge);
                left -= gap;
            }
        }
        return action;
    }

    private static void DrawPlaceRowMenu(Action draw)
    {
        if (!ImGui.IsPopupOpen(PlaceRowMenuPopupId)) return;
        using var style = PopupMenu.PushStyle(220f);
        using var popup = ImRaii.Popup(PlaceRowMenuPopupId);
        if (popup) draw();
    }

    private static bool PlaceMenuRow(FontAwesomeIcon icon, string label, string id, bool enabled = true, string? blocked = null, bool destructive = false)
    {
        Vector4? color = destructive ? UiSharedService.ThemeDestructive : null;
        bool clicked;
        using (ImRaii.Disabled(!enabled))
            clicked = PopupMenu.Row(icon, label, id, color, color) && enabled;
        if (!enabled && blocked != null) UiSharedService.AttachToolTip(blocked);
        return clicked;
    }
}
