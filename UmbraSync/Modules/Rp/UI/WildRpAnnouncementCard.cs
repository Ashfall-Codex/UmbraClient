using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Dto.WildRp;
using UmbraSync.Localization;
using UmbraSync.Services;
using UmbraSync.UI;

namespace UmbraSync.Modules.Rp.UI;

internal static class WildRpAnnouncementCard
{
    public static void Draw(WildRpAnnouncementDto announcement, UiSharedService uiShared, DalamudUtilService dalamudUtil,
        Vector2 min, Vector2 size, float zoom, bool tinted, bool isOwn)
    {
        var max = min + size;
        if (!ImGui.IsRectVisible(min, max)) return;

        using var id = ImRaii.PushId($"{announcement.Id}-{isOwn}");
        using var fontZoom = UiSharedService.PushListZoom(zoom);
        float scale = ImGuiHelpers.GlobalScale;
        float pad = 8f * zoom * scale;
        var level = StandaloneProfileUi.GetRpLevelStyle(announcement.RpLevel);
        var color = level?.Color ?? UiSharedService.AccentColor;

        ImGui.SetCursorScreenPos(min);
        ImGui.Dummy(size);
        UiSharedService.DrawListCardBackground("hover", min, max, tinted ? color : null);

        float iconSize = size.Y - pad * 2f;
        uiShared.DrawCardIcon(null, color, min + new Vector2(pad), iconSize, level?.Icon ?? FontAwesomeIcon.Compass);

        var time = isOwn ? FormatDuration(announcement.ExpiresAtUtc - DateTime.UtcNow) : FormatDuration(DateTime.UtcNow - announcement.CreatedAtUtc);
        float timeWidth = ImGui.CalcTextSize(time).X;
        float lineHeight = ImGui.GetTextLineHeight();
        float lineGap = 2f * zoom * scale;
        var message = UiSharedService.SanitizeOneLine(announcement.Message);
        int lines = message.Length > 0 ? 3 : 2;
        float textX = min.X + pad * 2f + iconSize;
        float textY = min.Y + (size.Y - lineHeight * lines - lineGap * (lines - 1)) / 2f;
        float textWidth = MathF.Max(40f * scale, max.X - pad - textX);

        var timePosition = new Vector2(max.X - pad - timeWidth, textY);
        ImGui.GetWindowDrawList().AddText(timePosition, ImGui.GetColorU32(ImGuiColors.DalamudGrey), time);
        if (ImGui.IsMouseHoveringRect(timePosition, timePosition + new Vector2(timeWidth, lineHeight)))
            UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get(isOwn ? "WildRp.ExpiresIn" : "WildRp.ActiveSince"), time));

        UiSharedService.DrawCardText(new Vector2(textX, textY), MathF.Max(40f * scale, textWidth - timeWidth - 8f * scale),
            DisplayName(announcement), UiSharedService.ThemeNavTextActive);

        textY += lineHeight + lineGap;
        var place = Place(announcement, dalamudUtil);
        if (level is { } rpLevel)
            UiSharedService.DrawCardTextRuns(new Vector2(textX, textY), textWidth, [(rpLevel.Label, color), ($" · {place}", ImGuiColors.DalamudGrey)], tooltipWhenCut: true);
        else
            UiSharedService.DrawCardText(new Vector2(textX, textY), textWidth, place, ImGuiColors.DalamudGrey);

        if (message.Length > 0)
            UiSharedService.DrawCardText(new Vector2(textX, textY + lineHeight + lineGap), textWidth, $"« {message} »", ImGuiColors.DalamudGrey3);
    }

    private static string DisplayName(WildRpAnnouncementDto announcement)
    {
        var name = string.IsNullOrWhiteSpace(announcement.RpFirstName)
            ? announcement.CharacterName ?? announcement.UserAlias ?? announcement.UserUID
            : string.Join(' ', new[] { announcement.RpTitle, announcement.RpFirstName, announcement.RpLastName }.Where(p => !string.IsNullOrWhiteSpace(p)));
        return UiSharedService.SanitizeOneLine(name);
    }

    private static string Place(WildRpAnnouncementDto announcement, DalamudUtilService dalamudUtil)
    {
        var world = dalamudUtil.WorldData.Value.TryGetValue((ushort)announcement.WorldId, out var knownWorld)
            ? knownWorld : announcement.WorldId.ToString(CultureInfo.InvariantCulture);
        var territory = dalamudUtil.TerritoryData.Value.TryGetValue(announcement.TerritoryId, out var knownTerritory)
            ? knownTerritory : announcement.TerritoryId.ToString(CultureInfo.InvariantCulture);
        var ward = announcement.WardId is > 0
            ? $", {string.Format(CultureInfo.CurrentCulture, Loc.Get("WildRp.Ward"), announcement.WardId)}" : string.Empty;
        return $"{territory}{ward} · {world}";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalMinutes < 1) return "< 1 min";
        return duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}h{duration.Minutes:D2}" : $"{(int)duration.TotalMinutes} min";
    }
}
