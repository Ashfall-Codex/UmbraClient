using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Numerics;
using UmbraSync.Localization;
using UmbraSync.Modules;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Notification;
using UmbraSync.UI.Components;
using UmbraSync.Utils;
using UmbraSync.WebAPI.SignalR.Utils;
using NotificationType = UmbraSync.MareConfiguration.Models.NotificationType;

namespace UmbraSync.UI;

public partial class CompactUi
{
    private const float NotificationRowPadding = 8f;
    private const float NotificationIconSize = 32f;
    private const float NotificationSpacing = 10f;
    private const float NotificationLineGap = 2f;
    private const float NotificationChildIndent = 18f;
    private const float NotificationDotRadius = 4f;
    private const float NotificationTitleScale = 1.15f;
    private const float NotificationMinTextWidth = 60f;
    private const int NotificationGroupSize = 3;
    private const string NotificationMenuPopupId = "##notificationMenu";
    private static readonly TimeSpan NotificationRefreshInterval = TimeSpan.FromSeconds(5);

    private sealed record NotificationRow(string Key, string Title, string Body, string Date, FontAwesomeIcon Icon, Vector4 Color)
    {
        public required IReadOnlyList<NotificationEntry> Entries { get; init; }
        public IReadOnlyList<NotificationRow> Children { get; init; } = [];
        public Action? Open { get; init; }
        public NotificationEntry Entry => Entries[0];
    }

    private readonly PlainCard _notificationCard = new();
    private readonly HashSet<string> _notificationsUnread = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _notificationsBusy = new(StringComparer.Ordinal);
    private readonly SettledList _notificationRequestsShown = new();
    private List<NotificationRow> _notificationRequests = [];
    private List<NotificationRow> _notificationEvents = [];
    private volatile bool _notificationsDirty = true;
    private DateTime _notificationsBuiltAt;
    private int _notificationsFrame;
    private bool _notificationSharesExpanded;

    private void DrawNotificationsSection()
    {
        RefreshNotificationRows();
        if (_notificationRequests.Count == 0 && _notificationEvents.Count == 0)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Bell, Loc.Get("EmptyState.Notifications.Title"), Loc.Get("EmptyState.Notifications.Hint"));
            return;
        }

        Action? action = DrawNotificationsHeader();
        bool hasHeadings = _notificationRequests.Count > 0 && _notificationEvents.Count > 0;
        bool isSettled = _notificationRequestsShown.IsSettled(_notificationRequests.ConvertAll(row => row.Key), Environment.TickCount64);
        if (_notificationRequests.Count > 0)
        {
            if (hasHeadings) DrawNotificationsHeading(Loc.Get("CompactUi.Notifications.Requests"));
            _notificationCard.Begin();
            for (int i = 0; i < _notificationRequests.Count; i++)
            {
                var answer = DrawNotificationRequest(_notificationRequests[i], i < _notificationRequests.Count - 1);
                if (isSettled) action = answer ?? action;
            }
            _notificationCard.End();
        }

        if (_notificationEvents.Count > 0)
        {
            if (hasHeadings) DrawNotificationsHeading(Loc.Get("CompactUi.Notifications.Recent"));
            _notificationCard.Begin();
            for (int i = 0; i < _notificationEvents.Count; i++)
            {
                var row = _notificationEvents[i];
                bool isLast = i == _notificationEvents.Count - 1;
                bool isExpanded = row.Children.Count > 0 && _notificationSharesExpanded;
                action = DrawNotificationEvent(row, isExpanded || !isLast) ?? action;
                if (!isExpanded) continue;
                for (int j = 0; j < row.Children.Count; j++)
                    action = DrawNotificationEvent(row.Children[j], j < row.Children.Count - 1 || !isLast, NotificationChildIndent) ?? action;
            }
            _notificationCard.End();
        }

        action?.Invoke();
    }

    private void RefreshNotificationRows()
    {
        int frame = ImGui.GetFrameCount();
        if (frame - _notificationsFrame > 1)
        {
            ImGui.SetScrollY(0f);
            _notificationsUnread.Clear();
            _notificationsDirty = true;
        }
        _notificationsFrame = frame;
        if (!_notificationsDirty && DateTime.UtcNow - _notificationsBuiltAt < NotificationRefreshInterval) return;

        _notificationsDirty = false;
        _notificationsBuiltAt = DateTime.UtcNow;
        List<NotificationRow> requests = [];
        List<NotificationRow> events = [];
        foreach (var entry in _notificationTracker.GetEntries())
        {
            if (!entry.IsRead) _notificationsUnread.Add(NotificationKeyOf(entry));
            (CanAnswerNotification(entry) ? requests : events).Add(BuildNotificationRow(entry));
        }
        _notificationRequests = requests;
        _notificationEvents = GroupReceivedShares(events);
        _notificationTracker.MarkAllRead();
    }

    private static string NotificationKeyOf(NotificationEntry entry) => $"{entry.Category}:{entry.Id}";

    private bool CanAnswerNotification(NotificationEntry entry) => entry.Kind == NotificationKind.Request && entry.Category switch
    {
        NotificationCategory.AutoDetect => _nearbyPending?.Pending.ContainsKey(entry.Id) ?? false,
        NotificationCategory.Establishment => _uiSharedService.Modules.IsEnabled(ModuleId.Rp) && AffiliationIdOf(entry) != null,
        _ => false,
    };

    private static Guid? AffiliationIdOf(NotificationEntry entry)
        => entry.Id.StartsWith(NotificationEntry.AffiliationRequestPrefix, StringComparison.Ordinal)
            && Guid.TryParse(entry.Id.AsSpan(NotificationEntry.AffiliationRequestPrefix.Length), out var id) ? id : null;

    private NotificationRow BuildNotificationRow(NotificationEntry entry)
    {
        string title = entry.Title;
        string body = entry.Description ?? string.Empty;
        if (entry is { Category: NotificationCategory.AutoDetect, Kind: NotificationKind.Request })
        {
            title = _nearbyPending?.LabelOf(entry.Id) ?? entry.Id;
            body = Loc.Get("AutoDetect.Notification.WantsToPair");
        }
        else if (entry.Category == NotificationCategory.McdfShare && body.Length == 0)
        {
            body = Loc.Get("Notification.McdfShare.Received.NoOwner");
        }

        string date = FormatNotificationDate(entry.CreatedAt);
        if (entry.Count > 1) date = Loc.Get("CompactUi.Notifications.Times", entry.Count) + " · " + date;
        bool isAlert = entry.Kind == NotificationKind.State
            || entry.Category is NotificationCategory.Performance or NotificationCategory.UserStatus or NotificationCategory.System;
        return new NotificationRow(NotificationKeyOf(entry), title, body, date, NotificationIconOf(entry),
            isAlert ? ImGuiColors.DalamudOrange : UiSharedService.ThemeAccentSoft)
        {
            Entries = [entry],
            Open = NotificationTargetOf(entry),
        };
    }

    private List<NotificationRow> GroupReceivedShares(List<NotificationRow> events)
    {
        var shares = events.Where(row => row.Entry.Category == NotificationCategory.McdfShare).ToList();
        if (shares.Count < NotificationGroupSize) return events;

        var newest = shares[0];
        var group = newest with
        {
            Key = "shares",
            Title = Loc.Get("CompactUi.Notifications.Shares", shares.Count),
            Body = string.Join(", ", shares.Select(row => row.Title)),
            Entries = shares.Select(row => row.Entry).ToList(),
            Children = shares,
            Open = () => _notificationSharesExpanded = !_notificationSharesExpanded,
        };
        return events.Where(row => row == newest || row.Entry.Category != NotificationCategory.McdfShare)
            .Select(row => row == newest ? group : row)
            .ToList();
    }

    private Action? NotificationTargetOf(NotificationEntry entry)
    {
        switch (entry.Category)
        {
            case NotificationCategory.McdfShare when entry.Target is { } shareId:
                return () =>
                {
                    _activeSection = CompactUiSection.CharacterDataHub;
                    _charaDataHubUi.OpenReceivedShare(shareId);
                };
            case NotificationCategory.Establishment when entry.Target is { } establishmentId && _uiSharedService.Modules.IsEnabled(ModuleId.Rp):
                return () => Mediator.Publish(new OpenEstablishmentDetailMessage(establishmentId));
            case NotificationCategory.Syncshell when _pairManager.Groups.Keys.Any(group => entry.Id.EndsWith(group.GID, StringComparison.Ordinal)):
                return () =>
                {
                    _activeSection = CompactUiSection.Social;
                    _socialSubSection = SocialSubSection.Syncshells;
                };
            case NotificationCategory.Place when _uiSharedService.Modules.IsEnabled(ModuleId.Housing):
                return entry.Id.StartsWith(NotificationEntry.EditedInCatalogPrefix, StringComparison.Ordinal)
                    ? () => Mediator.Publish(new OpenArrivalHubMessage(Catalog: true, Outdoor: false))
                    : () => Mediator.Publish(new OpenStagesHubMessage());
            case NotificationCategory.System or NotificationCategory.Connection
                when entry.Id is NotificationEntry.ClientOutdatedId or NotificationEntry.ClientIncompatibleId:
                return _uiSharedService.OpenPluginUpdates;
            default:
                return null;
        }
    }

    private static FontAwesomeIcon NotificationIconOf(NotificationEntry entry)
    {
        if (entry.Id is NotificationEntry.ClientOutdatedId or NotificationEntry.ClientIncompatibleId) return FontAwesomeIcon.ArrowCircleUp;
        if (entry.Id is NotificationEntry.SlotLeavingId) return FontAwesomeIcon.Clock;
        return entry.Category switch
        {
            NotificationCategory.AutoDetect => FontAwesomeIcon.UserPlus,
            NotificationCategory.Syncshell => FontAwesomeIcon.UserFriends,
            NotificationCategory.McdfShare => FontAwesomeIcon.ShareAlt,
            NotificationCategory.Connection => FontAwesomeIcon.Unlink,
            NotificationCategory.PluginIntegration => FontAwesomeIcon.Plug,
            NotificationCategory.Performance => FontAwesomeIcon.TachometerAlt,
            NotificationCategory.Profile => FontAwesomeIcon.UserCircle,
            NotificationCategory.System => FontAwesomeIcon.Server,
            NotificationCategory.Establishment => FontAwesomeIcon.Building,
            NotificationCategory.Place => FontAwesomeIcon.Upload,
            _ => FontAwesomeIcon.ExclamationCircle,
        };
    }

    private static string FormatNotificationDate(DateTime createdUtc)
    {
        var now = DateTime.Now;
        var local = createdUtc.ToLocalTime();
        var age = now - local;
        if (age < TimeSpan.FromMinutes(1)) return Loc.Get("CompactUi.Notifications.Date.Now");
        if (age < TimeSpan.FromHours(1)) return Loc.Get("CompactUi.Notifications.Date.Minutes", (int)age.TotalMinutes);
        if (local.Date == now.Date) return Loc.Get("CompactUi.Notifications.Date.Hours", (int)age.TotalHours);
        if (local.Date == now.Date.AddDays(-1)) return Loc.Get("CompactUi.Notifications.Date.Yesterday");
        return local.ToString(local.Year == now.Year ? "d MMM" : "d MMM yyyy", Loc.CurrentCulture);
    }

    private Action? DrawNotificationsHeader()
    {
        float scale = ImGuiHelpers.GlobalScale;
        float pad = NotificationRowPadding * scale;
        var start = ImGui.GetCursorPos();
        float right = start.X + ImGui.GetContentRegionAvail().X - pad;
        float height = ImGui.GetFrameHeight();
        using (UiSharedService.PushFontScale(NotificationTitleScale))
        {
            ImGui.SetCursorPos(start + new Vector2(pad, (height - ImGui.GetTextLineHeight()) / 2f));
            ImGui.TextUnformatted(Loc.Get("CompactUi.Sidebar.Notifications"));
        }

        Action? action = null;
        if (_notificationEvents.Count > 0)
        {
            string label = Loc.Get("CompactUi.Notifications.ClearAll");
            ImGui.SetCursorPos(start with { X = right - CapsuleButton.MeasureWidth(label) });
            if (CapsuleButton.DrawInline(label))
            {
                var cleared = _notificationEvents.SelectMany(row => row.Entries).ToList();
                action = () => _notificationTracker.Remove(cleared);
            }
        }
        ImGui.SetCursorPos(start with { Y = start.Y + height });
        ImGuiHelpers.ScaledDummy(4f);
        return action;
    }

    private static void DrawNotificationsHeading(string title)
    {
        using var indent = ImRaii.PushIndent(NotificationRowPadding * ImGuiHelpers.GlobalScale, false);
        UiSharedService.ColorText(title, ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(1f);
    }

    private Action? DrawNotificationEvent(NotificationRow row, bool isDivided, float indent = 0f)
    {
        using var rowId = ImRaii.PushId(row.Key);
        float scale = ImGuiHelpers.GlobalScale;
        float pad = NotificationRowPadding * scale;
        float gap = NotificationSpacing * scale;
        float iconSize = NotificationIconSize * scale;
        float width = ImGui.GetContentRegionAvail().X;
        bool isGroup = row.Children.Count > 0;
        var chevron = isGroup && _notificationSharesExpanded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight;
        var chevronSize = UiSharedService.GetIconSize(chevron);
        float right = width - pad - (row.Open != null ? chevronSize.X + gap : 0f);
        float dateWidth = ImGui.CalcTextSize(row.Date).X;
        float clearWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Times).X;
        float textX = indent * scale + pad + iconSize + gap;
        float textWidth = MathF.Max(NotificationMinTextWidth * scale, right - MathF.Max(dateWidth, clearWidth) - gap - textX);
        string body = isGroup ? UiSharedService.TruncateToWidth(row.Body, textWidth / UiSharedService.ContentFontScale) : row.Body;
        float titleHeight = MeasureNotificationText(row.Title, textWidth, 1f);
        float textHeight = MeasureNotificationText(titleHeight, body, textWidth);
        float height = MathF.Round(MathF.Max(iconSize, textHeight) + pad * 2f);

        var start = ImGui.GetCursorPos();
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(width, height);
        Action? action = null;
        if (ImGui.IsRectVisible(min, max))
        {
            var drawList = ImGui.GetWindowDrawList();
            bool isHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && ImGui.IsMouseHoveringRect(min, max);
            if (row.Open != null)
            {
                if (ImGui.InvisibleButton("##open", new Vector2(width, height))) action = row.Open;
                ImGui.SetItemAllowOverlap();
                if (isHovered)
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    drawList.AddRectFilled(min, max, ImGui.GetColorU32(UiSharedService.ThemeFrameBgHovered with { W = 0.45f }), UiSharedService.RadiusCard * scale);
                }
                IconTile.DrawGlyph(_uiSharedService.IconFont, chevron, min + new Vector2(width - pad - chevronSize.X, (height - chevronSize.Y) / 2f), ImGuiColors.DalamudGrey);
            }

            if (isHovered)
            {
                ImGui.SetCursorPos(start + new Vector2(right - clearWidth, (height - ImGui.GetFrameHeight()) / 2f));
                bool isCleared = _uiSharedService.IconButton(FontAwesomeIcon.Times);
                if (isCleared) action = () => _notificationTracker.Remove(row.Entries);
                else if (ImGui.IsItemHovered()) action = null;
                UiSharedService.AttachToolTip(Loc.Get("CompactUi.Notifications.Clear"));
            }
            else
            {
                drawList.AddText(min + new Vector2(right - dateWidth, (height - ImGui.GetTextLineHeight()) / 2f), ImGui.GetColorU32(ImGuiColors.DalamudGrey), row.Date);
            }

            DrawNotificationIcon(row, min + new Vector2(indent * scale + pad, (height - iconSize) / 2f), iconSize);
            DrawNotificationText(row.Title, body, min + new Vector2(textX, MathF.Round((height - textHeight) / 2f)), textWidth, titleHeight);
            if (isDivided) DrawNotificationDivider(min.X + textX, max.X - pad, max.Y);
        }

        EndNotificationRow(start, width, height);
        return action;
    }

    private Action? DrawNotificationRequest(NotificationRow row, bool isDivided)
    {
        using var rowId = ImRaii.PushId(row.Key);
        float scale = ImGuiHelpers.GlobalScale;
        float pad = NotificationRowPadding * scale;
        float gap = NotificationSpacing * scale;
        float iconSize = NotificationIconSize * scale;
        float width = ImGui.GetContentRegionAvail().X;
        float textX = pad + iconSize + gap;
        float textWidth = MathF.Max(NotificationMinTextWidth * scale, width - pad - textX);
        float titleHeight = MeasureNotificationText(row.Title, textWidth, 1f);
        float textHeight = MeasureNotificationText(titleHeight, row.Body, textWidth);
        float buttonsY = MathF.Round(pad + MathF.Max(iconSize, textHeight) + gap);
        float height = MathF.Round(buttonsY + ImGui.GetFrameHeight() + pad);

        var start = ImGui.GetCursorPos();
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(width, height);
        Action? action = null;
        if (ImGui.IsRectVisible(min, max) || ImGui.IsPopupOpen(NotificationMenuPopupId))
        {
            DrawNotificationIcon(row, min + new Vector2(pad, pad), iconSize);
            DrawNotificationText(row.Title, row.Body, min + new Vector2(textX, pad), textWidth, titleHeight);
            ImGui.GetWindowDrawList().AddText(min + new Vector2(textX, buttonsY + (ImGui.GetFrameHeight() - ImGui.GetTextLineHeight()) / 2f),
                ImGui.GetColorU32(ImGuiColors.DalamudGrey), row.Date);
            action = DrawNotificationAnswers(row, start + new Vector2(width - pad, buttonsY), width - pad - gap - textX - ImGui.CalcTextSize(row.Date).X);
            if (isDivided) DrawNotificationDivider(min.X + textX, max.X - pad, max.Y);
        }

        EndNotificationRow(start, width, height);
        return action;
    }

    private Action? DrawNotificationAnswers(NotificationRow row, Vector2 rightTop, float available)
    {
        bool canAnswer = _apiController.ServerState is ServerState.Connected && !_notificationsBusy.ContainsKey(row.Key);
        bool canBlock = row.Entry.Category == NotificationCategory.AutoDetect;
        float menuWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisH).X + NotificationRowPadding * ImGuiHelpers.GlobalScale;
        if (!canBlock) available -= menuWidth;
        var buttons = PromptButtons.ForRequest(canBlock);
        rightTop.X -= PromptButtons.Measure(buttons, available);
        ImGui.SetCursorPos(rightTop);
        Action? action = null;
        using (ImRaii.Disabled(!canAnswer))
        {
            var answer = PromptButtons.Draw(buttons, available);
            if (canAnswer) action = ActionFor(row, answer);
        }
        if (canBlock) return action;

        rightTop.X -= menuWidth;
        ImGui.SetCursorPos(rightTop);
        if (_uiSharedService.IconButton(FontAwesomeIcon.EllipsisH)) ImGui.OpenPopup(NotificationMenuPopupId);
        UiSharedService.AttachToolTip(Loc.Get("Places.Ui.More"));
        return DrawNotificationMenu(row) ?? action;
    }

    private Action? ActionFor(NotificationRow row, PromptAnswer answer) => answer switch
    {
        PromptAnswer.Accept => () => AnswerNotification(row, accept: true),
        PromptAnswer.Decline => () => AnswerNotification(row, accept: false),
        PromptAnswer.Block => () => _nearbyPending?.Block(row.Entry.Id),
        _ => null,
    };

    private Action? DrawNotificationMenu(NotificationRow row)
    {
        if (!ImGui.IsPopupOpen(NotificationMenuPopupId)) return null;
        using var style = PopupMenu.PushStyle(200f);
        using var popup = ImRaii.Popup(NotificationMenuPopupId);
        if (!popup) return null;

        Action? action = null;
        if (row.Open != null && PopupMenu.Row(FontAwesomeIcon.Building, Loc.Get("CompactUi.Notifications.OpenEstablishment"), "open")) action = row.Open;
        if (PopupMenu.Row(FontAwesomeIcon.Times, Loc.Get("CompactUi.Notifications.Clear"), "clear")) action = () => _notificationTracker.Remove(row.Entries);
        return action;
    }

    private void DrawNotificationIcon(NotificationRow row, Vector2 min, float size)
    {
        IconTile.Draw(_uiSharedService.IconFont, row.Icon, min, size, row.Color);
        if (!row.Entries.Any(entry => _notificationsUnread.Contains(NotificationKeyOf(entry)))) return;
        ImGui.GetWindowDrawList().AddCircleFilled(min + new Vector2(size - ImGuiHelpers.GlobalScale, ImGuiHelpers.GlobalScale),
            NotificationDotRadius * ImGuiHelpers.GlobalScale, ImGui.GetColorU32(UiSharedService.AccentColor));
    }

    private static float MeasureNotificationText(string text, float width, float fontScale)
        => ImGui.CalcTextSize(text, false, (width - ImGuiHelpers.GlobalScale) / fontScale).Y * fontScale;

    private static float MeasureNotificationText(float titleHeight, string body, float width) => body.Length == 0
        ? titleHeight
        : titleHeight + NotificationLineGap * ImGuiHelpers.GlobalScale + MeasureNotificationText(body, width, UiSharedService.ContentFontScale);

    private static void DrawNotificationText(string title, string body, Vector2 min, float width, float titleHeight)
    {
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize(), min, ImGui.GetColorU32(ImGuiCol.Text), title, width);
        if (body.Length == 0) return;
        drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize() * UiSharedService.ContentFontScale, min + new Vector2(0f, titleHeight + NotificationLineGap * ImGuiHelpers.GlobalScale),
            ImGui.GetColorU32(ImGuiColors.DalamudGrey), body, width);
    }

    private static void DrawNotificationDivider(float left, float right, float bottom)
    {
        float y = bottom + ImGuiHelpers.GlobalScale;
        ImGui.GetWindowDrawList().AddLine(new Vector2(left, y), new Vector2(right, y), ImGui.GetColorU32(UiSharedService.ThemeSeparator), ImGuiHelpers.GlobalScale);
    }

    private static void EndNotificationRow(Vector2 start, float width, float height)
    {
        ImGui.SetCursorPos(start);
        ImGui.Dummy(new Vector2(width, height));
        ImGui.SetCursorPosY(start.Y + height + NotificationLineGap * ImGuiHelpers.GlobalScale);
    }

    private void AnswerNotification(NotificationRow row, bool accept)
    {
        var entry = row.Entry;
        if (entry.Category == NotificationCategory.AutoDetect && !accept)
        {
            _nearbyPending?.Decline(entry.Id);
            return;
        }

        if (!_notificationsBusy.TryAdd(row.Key, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (entry.Category == NotificationCategory.AutoDetect && _nearbyPending != null) await _nearbyPending.AcceptOrReportAsync(entry.Id).ConfigureAwait(false);
                else if (AffiliationIdOf(entry) is { } affiliationId) await RespondToAffiliationAsync(affiliationId, accept).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to answer a notification request");
            }
            finally
            {
                _notificationsBusy.TryRemove(row.Key, out _);
            }
        });
    }

    private async Task RespondToAffiliationAsync(Guid affiliationId, bool accept)
    {
        if (await _apiController.EstablishmentAffiliationRespond(affiliationId, accept).ConfigureAwait(false))
        {
            Mediator.Publish(new EstablishmentChangedMessage());
            return;
        }

        Mediator.Publish(new NotificationMessage(Loc.Get("Establishment.Affiliation.RespondFailed.Title"),
            Loc.Get("Establishment.Affiliation.RespondFailed.Body"), NotificationType.Warning));
    }
}
