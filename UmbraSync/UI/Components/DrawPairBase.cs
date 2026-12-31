using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Data.Extensions;
using UmbraSync.Localization;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.UI.Handlers;

namespace UmbraSync.UI.Components;

public abstract class DrawPairBase
{
    protected readonly record struct RowBadge(FontAwesomeIcon Icon, Vector4 Color, Func<string> Tooltip, Action? OnClick = null);

    private const string MenuPopupId = "Row Flyout Menu";
    private const float BadgeScale = 0.8f;
    private const float ColumnGap = 10f;

    protected readonly ApiController _apiController;
    protected readonly UidDisplayHandler _displayHandler;
    protected readonly UiSharedService _uiSharedService;
    protected readonly MareMediator _mediator;
    protected readonly Pair _pair;
    private readonly CharaDataManager _charaDataManager;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly string _id;
    private readonly List<RowBadge> _badges = [];

    protected DrawPairBase(string id, Pair entry, ApiController apiController, UidDisplayHandler displayHandler,
        UiSharedService uiSharedService, MareMediator mediator, CharaDataManager charaDataManager,
        ServerConfigurationManager serverConfigurationManager)
    {
        _id = id;
        _pair = entry;
        _apiController = apiController;
        _displayHandler = displayHandler;
        _uiSharedService = uiSharedService;
        _mediator = mediator;
        _charaDataManager = charaDataManager;
        _serverConfigurationManager = serverConfigurationManager;
    }

    // Bord droit imposé par un conteneur plus étroit que la fenêtre (tiroir des favoris).
    [ThreadStatic] private static float? _rowRightLimit;

    public static IDisposable PushRowRightLimit(float screenX)
    {
        var previous = _rowRightLimit;
        _rowRightLimit = screenX;
        return new RowLimitScope(() => _rowRightLimit = previous);
    }

    private sealed class RowLimitScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    public Pair Pair => _pair;
    public string UID => _pair.UserData.UID;

    protected virtual bool CanInvite => false;
    protected virtual bool CanPause => true;
    protected virtual bool HasMenu => true;
    protected virtual bool ShowProfileTint => true;
    protected virtual string InviteTooltip => string.Empty;
    protected virtual void SendInvite() { }
    protected abstract void AddBadges(List<RowBadge> badges);
    protected abstract void DrawMenu();

    private static float PortraitSize => ImGui.GetFrameHeight() * 1.5f;
    private static float RowHeight => PortraitSize + 12f * ImGuiHelpers.GlobalScale;
    private static float TextInset => PortraitSize + 20f * ImGuiHelpers.GlobalScale;

    public static void DrawList(IReadOnlyList<DrawPairBase> rows, bool showPresence = false)
    {
        if (rows.Count == 0) return;

        float scale = ImGuiHelpers.GlobalScale;
        var origin = ImGui.GetCursorScreenPos();
        float right = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        if (_rowRightLimit is { } limit) right = MathF.Min(right, limit);
        float width = MathF.Max(right - origin.X, 1f);
        float gap = ColumnGap * scale;
        float zoom = UiSharedService.GetListZoom();
        int columns = UiSharedService.GetListColumns(width, gap, zoom);
        using var fontZoom = UiSharedService.PushListZoom(zoom);
        float columnWidth = (width - gap * (columns - 1)) / columns;
        int rowsPerColumn = (rows.Count + columns - 1) / columns;

        ImGui.Dummy(new Vector2(width, RowHeight * rowsPerColumn));
        var end = ImGui.GetCursorScreenPos();

        for (int column = 0; column < columns; column++)
        {
            int first = column * rowsPerColumn;
            int count = Math.Min(rowsPerColumn, rows.Count - first);
            if (count <= 0) break;
            DrawColumn(rows, first, count, origin + new Vector2(column * (columnWidth + gap), 0f), columnWidth, showPresence);
        }

        ImGui.SetCursorScreenPos(end);
    }

    private static void DrawColumn(IReadOnlyList<DrawPairBase> rows, int first, int count, Vector2 origin, float width, bool showPresence)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float rowHeight = RowHeight;
        float rounding = UiSharedService.RadiusCard * scale;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(origin, origin + new Vector2(width, rowHeight * count),
            ImGui.GetColorU32(UiSharedService.ThemeListCard), rounding);

        for (int i = 0; i < count; i++)
        {
            var min = origin + new Vector2(0f, rowHeight * i);
            var max = min + new Vector2(width, rowHeight);
            if (!ImGui.IsRectVisible(min, max)) continue;

            var corners = ImDrawFlags.RoundCornersNone;
            if (i == 0) corners = ImDrawFlags.RoundCornersTop;
            if (i == count - 1) corners = i == 0 ? ImDrawFlags.RoundCornersAll : ImDrawFlags.RoundCornersBottom;

            var row = rows[first + i];
            using (ImRaii.PushId(row._id))
                row.DrawRow(min, max, rounding, corners, showPresence);

            if (i < count - 1)
            {
                drawList.AddLine(new Vector2(min.X + TextInset, max.Y), max,
                    ImGui.GetColorU32(UiSharedService.ThemeSeparator), scale);
            }
        }
    }

    private void DrawRow(Vector2 min, Vector2 max, float rounding, ImDrawFlags corners, bool showPresence)
    {
        bool hovered = ImGui.IsPopupOpen(MenuPopupId)
            || (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem)
                && ImGui.IsMouseHoveringRect(min, max));
        CollectBadges();
        var (name, isRawUid, profile) = _displayHandler.GetRowIdentity(_pair);
        float hover = UiSharedService.AnimateHover("hover", hovered);
        UiSharedService.DrawCardTint(ShowProfileTint ? _displayHandler.GetRowTint(profile) : null, min, max, rounding, corners,
            dimmed: !_pair.IsOnline || _pair.IsPaused, hover);
        DrawPortrait(min, name, isRawUid, profile, showPresence);

        float scale = ImGuiHelpers.GlobalScale;
        float actionsLeft = DrawActions(min, max, hovered, hover);
        float nameLeft = min.X + TextInset;
        float nameWidth = MathF.Max(actionsLeft - 6f * scale - nameLeft - _badges.Sum(badge => BadgeWidth(badge.Icon)), 24f * scale);

        ImGui.SetCursorScreenPos(new Vector2(nameLeft, min.Y + (max.Y - min.Y - ImGui.GetTextLineHeight()) / 2f));
        var nameColor = isRawUid || !_pair.IsOnline ? ImGuiColors.DalamudGrey : UiSharedService.ThemeNavTextActive;
        float used = _displayHandler.DrawPairText(_id, _pair, name, nameWidth, nameColor);

        DrawBadges(nameLeft + used, min.Y, max.Y);
    }

    private void DrawPortrait(Vector2 rowMin, string name, bool isRawUid, UmbraProfileData? profile, bool showPresence)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float size = PortraitSize;
        var pos = rowMin + new Vector2(8f * scale, (RowHeight - size) / 2f);
        ImGui.SetCursorScreenPos(pos);
        bool clicked = ImGui.InvisibleButton("##portrait", new Vector2(size));
        bool hovered = ImGui.IsItemHovered();

        _displayHandler.DrawRowPortrait(_pair, profile, isRawUid ? string.Empty : name, pos, size);
        if (showPresence && (_pair.IsOnline || _pair.IsVisible))
        {
            var center = pos + new Vector2(size - 2f * scale);
            var drawList = ImGui.GetWindowDrawList();
            drawList.AddCircleFilled(center, 5f * scale, ImGui.GetColorU32(UiSharedService.ThemeWindowBg));
            drawList.AddCircleFilled(center, 3.5f * scale,
                ImGui.GetColorU32(_pair.IsVisible ? UiSharedService.ThemeVisible : UiSharedService.ThemeOnline));
        }

        if (_pair.IsVisible)
        {
            if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (clicked) _mediator.Publish(new TargetPairMessage(_pair));
        }
        if (hovered) UiSharedService.AttachToolTip(BuildPresenceTooltip());
    }

    private string BuildPresenceTooltip()
    {
        var entryUid = _pair.UserData.AliasOrUID;
        if (_pair.IsPaused)
        {
            var reasons = new List<string>();
            if (_pair.OwnPermissions.IsPaused())
                reasons.Add(string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.PausedByYou"), entryUid));
            if (_pair.OtherPermissions.IsPaused())
                reasons.Add(string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.PausedByOther"), entryUid));
            return reasons.Count > 0
                ? string.Join(Environment.NewLine, reasons)
                : string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.Paused"), entryUid);
        }

        if (!_pair.IsVisible)
        {
            if (!_pair.IsOnline) return string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.Offline"), entryUid);
            return _pair.UserPair == null
                ? Loc.Get("GroupPair.OnlineSyncshellOnly")
                : string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.Online"), entryUid);
        }

        var tooltip = string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.VisibleHeader"), entryUid, _pair.PlayerName)
            + Environment.NewLine + Loc.Get("GroupPair.VisibleTarget");
        if (_pair.LastAppliedDataBytes < 0) return tooltip;

        tooltip += UiSharedService.TooltipSeparator + Loc.Get("GroupPair.VisibleMods") + Environment.NewLine
            + string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.VisibleFiles"), UiSharedService.ByteToString(_pair.LastAppliedDataBytes, true));
        if (_pair.LastAppliedApproximateVRAMBytes >= 0)
            tooltip += Environment.NewLine + string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.VisibleVram"), UiSharedService.ByteToString(_pair.LastAppliedApproximateVRAMBytes, true));
        if (_pair.LastAppliedDataTris >= 0)
        {
            tooltip += Environment.NewLine + string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.VisibleTris"),
                _pair.LastAppliedDataTris > 1000 ? (_pair.LastAppliedDataTris / 1000d).ToString("0.0'k'", CultureInfo.CurrentCulture) : _pair.LastAppliedDataTris.ToString(CultureInfo.CurrentCulture));
        }
        return tooltip;
    }

    private void CollectBadges()
    {
        _badges.Clear();
        AddBadges(_badges);
        if (_charaDataManager.SharedWithYouData.TryGetValue(_pair.UserData, out var sharedData))
        {
            _badges.Add(new RowBadge(FontAwesomeIcon.Running, UiSharedService.ThemeTextAccent,
                () => string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.SharedData"), sharedData.Count)
                    + UiSharedService.TooltipSeparator + Loc.Get("DrawUserPair.SharedDataHint"),
                () => _mediator.Publish(new OpenCharaDataHubWithFilterMessage(_pair.UserData))));
        }
    }

    private static float BadgeWidth(FontAwesomeIcon icon)
        => UiSharedService.GetIconSize(icon).X * BadgeScale + 7f * ImGuiHelpers.GlobalScale;

    private void DrawBadges(float x, float top, float bottom)
    {
        for (int i = 0; i < _badges.Count; i++)
        {
            var badge = _badges[i];
            var size = UiSharedService.GetIconSize(badge.Icon) * BadgeScale;
            x += 7f * ImGuiHelpers.GlobalScale;
            ImGui.SetCursorScreenPos(new Vector2(x, top));
            using var id = ImRaii.PushId(i);
            if (ImGui.InvisibleButton("##badge", new Vector2(size.X, bottom - top))) badge.OnClick?.Invoke();
            if (ImGui.IsItemHovered())
            {
                if (badge.OnClick != null) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                UiSharedService.AttachToolTip(badge.Tooltip());
            }
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), ImGui.GetFontSize() * BadgeScale,
                    new Vector2(x, top + (bottom - top - size.Y) / 2f), ImGui.GetColorU32(badge.Color), badge.Icon.ToIconString());
            }
            x += size.X;
        }
    }

    private float DrawActions(Vector2 min, Vector2 max, bool hovered, float hover)
    {
        float gap = 2f * ImGuiHelpers.GlobalScale;
        float buttonTop = min.Y + (max.Y - min.Y - ImGui.GetFrameHeight()) / 2f;
        float menuWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisH).X;
        float pauseWidth = MathF.Max(_uiSharedService.GetIconButtonSize(FontAwesomeIcon.Pause).X, _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Play).X);
        float inviteWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.UserPlus).X;
        float menuX = max.X - 5f * ImGuiHelpers.GlobalScale - menuWidth;
        float pauseX = menuX - gap - pauseWidth;
        float inviteX = pauseX - gap - inviteWidth;
        bool pausedByYou = CanPause && _pair.OwnPermissions.IsPaused();

        using (ImRaii.PushColor(ImGuiCol.Button, UiSharedService.ThemeChildBg))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, UiSharedService.RadiusControl * ImGuiHelpers.GlobalScale))
        {
            if (hovered && CanInvite)
            {
                using var fade = ImRaii.PushStyle(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * hover);
                if (DrawActionButton(FontAwesomeIcon.UserPlus, UiSharedService.ThemeNavText, inviteX, buttonTop)) SendInvite();
                if (ImGui.IsItemHovered()) UiSharedService.AttachToolTip(AppendSeenInfo(InviteTooltip));
            }

            if ((hovered && CanPause) || pausedByYou)
            {
                using var fade = ImRaii.PushStyle(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * hover, !pausedByYou);
                if (DrawActionButton(pausedByYou ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause,
                        pausedByYou ? ImGuiColors.DalamudOrange : UiSharedService.ThemeNavText, pauseX, buttonTop))
                    TogglePause();
                AttachPauseToolTip(pausedByYou);
            }

            if (HasMenu && DrawActionButton(FontAwesomeIcon.EllipsisH, UiSharedService.ThemeNavText, menuX, buttonTop)) ImGui.OpenPopup(MenuPopupId);
        }

        DrawMenuPopup();
        return CanPause ? inviteX : menuX;
    }

    private bool DrawActionButton(FontAwesomeIcon icon, Vector4 color, float x, float y)
    {
        ImGui.SetCursorScreenPos(new Vector2(x, y));
        using var textColor = ImRaii.PushColor(ImGuiCol.Text, color);
        return icon == FontAwesomeIcon.Pause
            ? _uiSharedService.IconPauseButtonCentered(hoverFill: UiSharedService.ThemeListButtonHovered)
            : _uiSharedService.IconButtonCentered(icon, hoverFill: UiSharedService.ThemeListButtonHovered);
    }

    private void DrawMenuPopup()
    {
        if (!ImGui.IsPopupOpen(MenuPopupId)) return;

        using (PopupMenu.PushStyle(270f))
        {
            if (!ImGui.BeginPopup(MenuPopupId)) return;
            DrawMenu();
            ImGui.EndPopup();
        }
    }

    protected void DrawPauseMenuRow()
    {
        bool pausedByYou = _pair.OwnPermissions.IsPaused();
        if (PopupMenu.Row(pausedByYou ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, Loc.Get(pausedByYou ? "GroupPair.Menu.Resume" : "GroupPair.Menu.Pause"), "pause"))
        {
            TogglePause();
            ImGui.CloseCurrentPopup();
        }
    }

    private void TogglePause() => _mediator.Publish(new PauseMessage(_pair.UserData));

    private void AttachPauseToolTip(bool pausedByYou)
    {
        if (!ImGui.IsItemHovered()) return;
        var key = pausedByYou ? "DrawUserPair.Resume" : "DrawUserPair.Pause";
        UiSharedService.AttachToolTip(AppendSeenInfo(string.Format(CultureInfo.CurrentCulture, Loc.Get(key), _pair.UserData.AliasOrUID)));
    }

    protected string AppendSeenInfo(string tooltip)
    {
        if (_pair.IsVisible) return tooltip;

        var lastSeen = _serverConfigurationManager.GetNameForUid(_pair.UserData.UID);
        if (string.IsNullOrWhiteSpace(lastSeen)) return tooltip;

        return tooltip + " " + string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.SeenAs"), lastSeen);
    }
}
