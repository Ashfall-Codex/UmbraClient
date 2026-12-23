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
    private const float HubPagePadding = 8f;
    private const float HubIntroMinWidth = 240f;

    private static Vector2 BeginTrailingRow(float rowWidth, float trailingWidth, out float textLimitX, float? rowHeight = null)
    {
        float startX = ImGui.GetCursorPosX();
        float rowY = ImGui.GetCursorPosY();
        textLimitX = startX + rowWidth - trailingWidth - ImGui.GetStyle().ItemSpacing.X * 2f;
        ImGui.SetCursorPosY(rowY + MathF.Max(0f, ((rowHeight ?? CapsuleButton.HitRegionHeight) - ImGui.GetTextLineHeight()) / 2f));
        return new Vector2(startX + rowWidth - trailingWidth, rowY);
    }

    private static bool BeginSectionCardWithAction(string title, FontAwesomeIcon icon, string actionLabel, string actionTooltip, bool disabled)
    {
        UiSharedService.EndSectionCard();
        float titleY = ImGui.GetCursorPosY() + 4f * ImGuiHelpers.GlobalScale + ImGui.GetStyle().ItemSpacing.Y;
        UiSharedService.BeginSectionCard(title, icon);

        var content = ImGui.GetCursorPos();
        ImGui.SetCursorPos(new Vector2(
            content.X + ImGui.GetContentRegionAvail().X - CapsuleButton.MeasureWidth(actionLabel),
            titleY - (ImGui.GetFrameHeight() - ImGui.GetTextLineHeight()) / 2f));
        bool clicked;
        using (ImRaii.Disabled(disabled))
            clicked = CapsuleButton.DrawInline(actionLabel);
        UiSharedService.AttachToolTip(actionTooltip);
        ImGui.SetCursorPos(content);
        return clicked;
    }

    private static bool DrawHubPageHeader(string intro, string actionLabel, FontAwesomeIcon actionIcon)
        => DrawHubPageHeader(intro, actionLabel, actionIcon, null, null, out _);

    private static bool DrawHubPageHeader(string intro, string actionLabel, FontAwesomeIcon actionIcon,
        string? secondaryLabel, FontAwesomeIcon? secondaryIcon, out bool secondaryClicked, string? actionBlocked = null)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float pad = HubPagePadding * scale;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float trailing = CapsuleButton.MeasureWidth(actionLabel, actionIcon);
        if (secondaryLabel != null) trailing += CapsuleButton.MeasureWidth(secondaryLabel, secondaryIcon) + spacing;

        using var indent = ImRaii.PushIndent(pad, false);
        float rowWidth = ImGui.GetContentRegionAvail().X - pad;
        if (rowWidth - trailing < HubIntroMinWidth * scale)
        {
            UiSharedService.ColorTextWrapped(intro, ImGuiColors.DalamudGrey, ImGui.GetCursorPosX() + rowWidth);
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), ImGui.GetCursorPosX() + rowWidth - trailing));
        }
        else
        {
            var pos = BeginTrailingRow(rowWidth, trailing, out float limit);
            ImGui.PushTextWrapPos(limit);
            ImGui.TextColored(ImGuiColors.DalamudGrey, intro);
            ImGui.PopTextWrapPos();
            ImGui.SameLine();
            ImGui.SetCursorPos(pos);
        }

        float rowY = ImGui.GetCursorPosY();
        secondaryClicked = false;
        if (secondaryLabel != null)
        {
            secondaryClicked = CapsuleButton.Draw(secondaryLabel, secondaryIcon);
            ImGui.SameLine();
            ImGui.SetCursorPosY(rowY);
        }
        bool clicked;
        using (ImRaii.Disabled(actionBlocked != null))
            clicked = CapsuleButton.Draw(actionLabel, actionIcon) && actionBlocked == null;
        if (actionBlocked != null) UiSharedService.AttachToolTip(actionBlocked);
        return clicked;
    }

    private static void DrawHubPageStatus(string? progress, string? error, string? success, string? warning = null)
    {
        bool hasProgress = !string.IsNullOrEmpty(progress);
        bool hasError = !string.IsNullOrEmpty(error);
        bool hasSuccess = !hasError && !string.IsNullOrEmpty(success);
        bool hasWarning = !string.IsNullOrEmpty(warning);
        if (hasProgress || hasError || hasSuccess || hasWarning)
        {
            float pad = HubPagePadding * ImGuiHelpers.GlobalScale;
            using var indent = ImRaii.PushIndent(pad, false);
            float wrap = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - pad;
            if (hasWarning) UiSharedService.ColorTextWrapped(warning!, ImGuiColors.DalamudYellow, wrap);
            if (hasProgress) UiSharedService.ColorTextWrapped(progress!, ImGuiColors.DalamudYellow, wrap);
            if (hasError) UiSharedService.ColorTextWrapped(error!, ImGuiColors.DalamudRed, wrap);
            if (hasSuccess) UiSharedService.ColorTextWrapped(success!, ImGuiColors.HealerGreen, wrap);
        }
        ImGuiHelpers.ScaledDummy(2f);
    }

    private static bool DrawHubFormFooter(string? hint, string cancelLabel, string confirmLabel, FontAwesomeIcon confirmIcon,
        bool canConfirm, string? confirmTooltip, out bool cancelled)
    {
        float trailing = CapsuleButton.MeasureWidth(cancelLabel) + ImGui.GetStyle().ItemSpacing.X + CapsuleButton.MeasureWidth(confirmLabel, confirmIcon);
        var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, trailing, out float limit);
        if (!string.IsNullOrEmpty(hint))
        {
            ImGui.PushTextWrapPos(limit);
            ImGui.TextColored(ImGuiColors.DalamudGrey, hint);
            ImGui.PopTextWrapPos();
            ImGui.SameLine();
        }
        ImGui.SetCursorPos(pos);
        cancelled = CapsuleButton.Draw(cancelLabel);
        ImGui.SameLine();
        ImGui.SetCursorPosY(pos.Y);
        bool confirmed;
        using (ImRaii.Disabled(!canConfirm))
        {
            confirmed = CapsuleButton.Draw(confirmLabel, confirmIcon) && canConfirm;
        }
        if (!string.IsNullOrEmpty(confirmTooltip))
            UiSharedService.AttachToolTip(confirmTooltip);
        return confirmed;
    }

    private void DrawGposeTargetBar()
    {
        const string popupId = "##gposeTargetPicker";
        using var barId = ImRaii.PushId("gposeTargetBar");
        UiSharedService.BeginSectionCard(Loc.Get("CharaDataHub.Apply.TargetLabel"), FontAwesomeIcon.Crosshairs);

        string changeLabel = Loc.Get("CharaDataHub.Target.Change");
        string revertLabel = Loc.Get("CharaDataHub.Target.Revert");
        float trailing = CapsuleButton.MeasureWidth(changeLabel) + ImGui.GetStyle().ItemSpacing.X + CapsuleButton.MeasureWidth(revertLabel);
        var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, trailing, out float limit);
        string target = _hasValidGposeTarget ? CharaName(_gposeTarget) : Loc.Get("CharaDataHub.Target.None");
        string shownTarget = UiSharedService.TruncateToWidth(target, MathF.Max(60f * ImGuiHelpers.GlobalScale, limit - ImGui.GetCursorPosX()));
        UiSharedService.ColorText(shownTarget, _hasValidGposeTarget ? ImGuiColors.DalamudWhite : ImGuiColors.DalamudYellow);
        if (!_hasValidGposeTarget) UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Target.None.Tooltip"));
        else if (shownTarget.Length != target.Length) UiSharedService.AttachToolTip(target);

        ImGui.SameLine();
        ImGui.SetCursorPos(pos);
        if (CapsuleButton.Draw(changeLabel)) ImGui.OpenPopup(popupId);
        UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Target.Change.Tooltip"));
        if (ImGui.IsPopupOpen(popupId)) DrawGposeTargetPicker(popupId);

        ImGui.SameLine();
        ImGui.SetCursorPosY(pos.Y);
        var handled = _hasValidGposeTarget ? _charaDataManager.HandledCharaData.GetValueOrDefault(_gposeTarget) : null;
        using (ImRaii.Disabled(handled == null))
        {
            if (CapsuleButton.Draw(revertLabel) && handled != null) _charaDataManager.RevertChara(handled);
        }
        UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Target.Revert.Tooltip"));

        DrawApplicationProgress();
        UiSharedService.EndSectionCard();
    }

    private void DrawGposeTargetPicker(string popupId)
    {
        using var style = PopupMenu.PushStyle(200f);
        using var popup = ImRaii.Popup(popupId);
        if (!popup) return;

        var currentAddress = _gposeTargetAddressPoll.Poll(_logger);
        int index = 0;
        foreach (var actor in _dalamudUtilService.GetGposeCharactersFromObjectTable())
        {
            if (actor == null) continue;
            var icon = actor.Address == currentAddress ? FontAwesomeIcon.Check : FontAwesomeIcon.User;
            if (!PopupMenu.Row(icon, CharaName(actor.Name.TextValue), "actor" + index++)) continue;
            unsafe
            {
                _dalamudUtilService.GposeTarget = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address;
            }
        }
        if (index == 0) UiSharedService.ColorText(Loc.Get("CharaDataHub.Target.NoActors"), ImGuiColors.DalamudGrey);
    }

    private void DrawApplicationProgress()
    {
        if (_charaDataManager.DataApplicationTask == null) return;

        DisableDisabled(() =>
        {
            string cancelLabel = Loc.Get("CharaDataHub.CancelApplication");
            string progress = _charaDataManager.DataApplicationProgress;
            var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, CapsuleButton.MeasureWidth(cancelLabel), out float limit);
            ImGui.PushTextWrapPos(limit);
            ImGui.TextColored(UiSharedService.AccentColor, string.IsNullOrEmpty(progress) ? Loc.Get("CharaDataHub.ApplyingData") : progress);
            ImGui.PopTextWrapPos();
            UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.ApplicationWarning"));
            ImGui.SameLine();
            ImGui.SetCursorPos(pos);
            if (CapsuleButton.Draw(cancelLabel)) _charaDataManager.CancelDataApplication();
        });
    }
}