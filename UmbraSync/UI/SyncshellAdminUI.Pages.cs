using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Data.Enum;
using UmbraSync.API.Data.Extensions;
using UmbraSync.API.Dto.Group;
using UmbraSync.API.Dto.Slot;
using UmbraSync.Localization;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;
using NotificationType = UmbraSync.MareConfiguration.Models.NotificationType;

namespace UmbraSync.UI;

public partial class SyncshellAdminUI
{
    private const long MemberRowsCacheMs = 500;
    private const int MaxTags = 20;

    private static string Text(string key) => Loc.Get("SyncshellAdmin." + key);

    private static string Text(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, Text(key), args);

    private static void DrawHint(string text) => UiSharedService.ColorTextWrapped(text, ImGuiColors.DalamudGrey);

    private static void DrawNotice(string? text)
    {
        if (!string.IsNullOrEmpty(text)) UiSharedService.ColorTextWrapped(text, ImGuiColors.DalamudYellow);
    }

    private static bool DrawToggleRow(string id, string label, bool value, out bool newValue, string? hint = null)
    {
        newValue = value;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, ImGui.GetContentRegionAvail().X - ToggleSwitch.MeasureWidth("##" + id)));
        bool changed = ToggleSwitch.Draw("##" + id, ref newValue);
        if (hint != null) DrawHint(hint);
        return changed;
    }

    private static bool DrawGuardedCapsule(string label, FontAwesomeIcon icon, bool unlocked, string tooltip,
        CapsuleButtonRole role = CapsuleButtonRole.Destructive)
    {
        bool clicked;
        using (ImRaii.Disabled(!unlocked))
            clicked = CapsuleButton.DrawInline(label, icon, role);
        UiSharedService.AttachToolTip(tooltip);
        return clicked && unlocked;
    }

    // Vrai pour « Enregistrer », faux pour « Annuler », null tant que rien n'est choisi.
    private static bool? DrawSaveBar(string id, bool canSave, bool busy)
    {
        bool? answer = null;
        using var pushId = ImRaii.PushId(id);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(2f);
        ImGui.AlignTextToFramePadding();
        UiSharedService.ColorText(Text("Unsaved"), ImGuiColors.DalamudYellow);
        CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(Text("Cancel")) + ImGui.GetStyle().ItemSpacing.X
            + CapsuleButton.MeasureWidth(Text("Save"), FontAwesomeIcon.Check));
        using (ImRaii.Disabled(busy))
        {
            if (CapsuleButton.DrawInline(Text("Cancel"))) answer = false;
            ImGui.SameLine();
            using (ImRaii.Disabled(!canSave))
            {
                if (CapsuleButton.DrawInline(Text("Save"), FontAwesomeIcon.Check, CapsuleButtonRole.Confirm)) answer = true;
            }
        }
        return answer;
    }

    private void DrawMembersPage()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##memberfilter", Loc.Get("Syncshell.Members.Filter.Placeholder"), ref _memberFilter, 255);
        ImGuiHelpers.ScaledDummy(4f);

        RefreshMemberRows();
        if (_staffRows.Count == 0 && _memberRows.Count == 0)
        {
            DrawHint(Text(string.IsNullOrWhiteSpace(_memberFilter) ? "Users.Empty" : "Users.NoMatch"));
            return;
        }

        DrawMemberSection(Text("Users.Staff"), _staffRows);
        DrawMemberSection(Text("Users.Others"), _memberRows);
    }

    private static void DrawMemberSection(string title, List<DrawGroupPair> rows)
    {
        if (rows.Count == 0) return;
        DrawHint(title);
        ImGuiHelpers.ScaledDummy(1f);
        DrawPairBase.DrawList(rows, showPresence: true);
        ImGuiHelpers.ScaledDummy(6f);
    }

    private void RefreshMemberRows()
    {
        long now = Environment.TickCount64;
        if (now - _memberRowsTick < MemberRowsCacheMs && string.Equals(_memberRowsFilter, _memberFilter, StringComparison.Ordinal)) return;
        _memberRowsTick = now;
        _memberRowsFilter = _memberFilter;
        _staffRows.Clear();
        _memberRows.Clear();
        if (!_pairManager.GroupPairs.TryGetValue(GroupFullInfo, out var pairs)) return;

        var members = pairs
            .Where(MatchesFilter)
            .Select(pair => (Pair: pair, Info: pair.GroupPair.GetValueOrDefault(GroupFullInfo), Name: pair.GetNote() ?? pair.UserData.AliasOrUID))
            .Where(member => member.Info != null)
            .OrderByDescending(member => IsGroupOwner(member.Pair))
            .ThenByDescending(member => member.Info!.GroupPairStatusInfo.IsModerator())
            .ThenByDescending(member => member.Info!.GroupPairStatusInfo.IsPinned())
            .ThenByDescending(member => member.Pair.IsOnline)
            .ThenBy(member => member.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var (pair, info, _) in members)
        {
            if (!_rowsByUid.TryGetValue(pair.UserData.UID, out var row) || !ReferenceEquals(row.Pair, pair))
                _rowsByUid[pair.UserData.UID] = row = _createMemberRow(pair, GroupFullInfo, info!);
            else
                row.UpdateData(GroupFullInfo, info!);

            bool isStaff = IsGroupOwner(pair) || info!.GroupPairStatusInfo.IsModerator() || info.GroupPairStatusInfo.IsPinned();
            (isStaff ? _staffRows : _memberRows).Add(row);
        }
    }

    private bool IsGroupOwner(Pair pair) => string.Equals(pair.UserData.UID, GroupFullInfo.OwnerUID, StringComparison.Ordinal);

    private bool MatchesFilter(Pair pair)
    {
        var filter = _memberFilter.Trim();
        return filter.Length == 0 || _uidDisplayHandler.MatchesFilter(pair, filter);
    }

    private void DrawBansPage()
    {
        if (!_bansRequested)
        {
            _bansRequested = true;
            _bannedUsersTask = _apiController.GroupGetBannedUsers(new GroupDto(GroupFullInfo.Group));
        }

        UiSharedService.BeginSectionCard(Text("Page.Bans"), FontAwesomeIcon.Ban);
        if (_bannedUsersTask != null) DrawHint(Text("Bans.Loading"));
        else if (_bansFailed) DrawNotice(Text("ListFailed"));
        else if (_bannedUsers.Count == 0) DrawHint(Text("Bans.Empty"));

        if (_bannedUsers.Count > 0)
        {
            var unbanLabel = Text("Bans.Unban");
            using var table = ImRaii.Table("bans", 2, ImGuiTableFlags.BordersInnerH);
            if (table)
            {
                ImGui.TableSetupColumn("who", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("action", ImGuiTableColumnFlags.WidthFixed, CapsuleButton.MeasureWidth(unbanLabel));
                foreach (var banned in _bannedUsers.ToList())
                {
                    using var rowId = ImRaii.PushId(banned.UID);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(string.IsNullOrEmpty(banned.UserAlias) ? banned.UID : $"{banned.UserAlias} ({banned.UID})");
                    if (!string.IsNullOrWhiteSpace(banned.Reason)) UiSharedService.TextWrapped(banned.Reason);
                    DrawHint(Text("Bans.Details", DisplayNameOf(banned.BannedBy), banned.BannedOn.ToLocalTime().ToString("g", Loc.CurrentCulture)));
                    ImGui.TableNextColumn();
                    if (CapsuleButton.DrawInline(unbanLabel)) _ = UnbanAsync(banned);
                }
            }
        }

        using (ImRaii.Disabled(_bannedUsersTask != null))
        {
            if (CapsuleButton.DrawInline(Text("Bans.Refresh"), FontAwesomeIcon.Sync)) _bansRequested = false;
        }
    }

    private async Task UnbanAsync(BannedGroupUserDto banned)
    {
        if (await RunServerCallAsync(() => _apiController.GroupUnbanUser(banned)).ConfigureAwait(false))
            _bannedUsers = _bannedUsers.Where(b => !string.Equals(b.UID, banned.UID, StringComparison.Ordinal)).ToList();
    }

    private string DisplayNameOf(string? uid)
    {
        if (string.IsNullOrEmpty(uid)) return "?";
        if (string.Equals(uid, _apiController.UID, StringComparison.Ordinal)) return Text("Bans.You");
        var pair = _pairManager.GetPairByUID(uid);
        return pair == null ? uid : pair.GetNote() ?? pair.UserData.AliasOrUID;
    }

    private void DrawCleanupPage()
    {
        bool ctrl = UiSharedService.CtrlPressed();
        var ctrlHint = UiSharedService.TooltipSeparator + Text("Cleanup.CtrlHint");

        UiSharedService.BeginSectionCard(Text("Cleanup.InactiveTitle"), FontAwesomeIcon.UserClock);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Text("Cleanup.PruneDaysLabel"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(110f * ImGuiHelpers.GlobalScale);
        using (var combo = ImRaii.Combo("##prunedays", Text("Cleanup.PruneDaysEntry", _pruneDays)))
        {
            if (combo)
            {
                foreach (int days in PruneDayChoices)
                {
                    if (!ImGui.Selectable(Text("Cleanup.PruneDaysEntry", days), days == _pruneDays)) continue;
                    _pruneDays = days;
                    _pruneTestTask = null;
                    _pruneTask = null;
                }
            }
        }
        CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(Text("Cleanup.CheckInactive"), FontAwesomeIcon.Search));
        using (ImRaii.Disabled(_pruneTestTask is { IsCompleted: false } || _pruneTask is { IsCompleted: false }))
        {
            if (CapsuleButton.DrawInline(Text("Cleanup.CheckInactive"), FontAwesomeIcon.Search))
            {
                _pruneTestTask = _apiController.GroupPrune(new(GroupFullInfo.Group), _pruneDays, execute: false);
                _pruneTask = null;
            }
        }
        DrawHint(Text("Cleanup.PruneNote"));
        DrawPruneResult(ctrl, ctrlHint);

        UiSharedService.BeginSectionCard(Text("Cleanup.Clear"), FontAwesomeIcon.Broom);
        DrawHint(Text("Cleanup.ClearTooltip"));
        if (DrawGuardedCapsule(Text("Cleanup.Clear") + "##clear", FontAwesomeIcon.Broom, ctrl, Text("Cleanup.ClearTooltip") + ctrlHint))
            _ = RunServerCallAsync(() => _apiController.GroupClear(new(GroupFullInfo.Group)));
    }

    private void DrawPruneResult(bool ctrl, string ctrlHint)
    {
        if (_pruneTestTask is { } search)
        {
            if (!search.IsCompleted) DrawNotice(Text("Cleanup.PruneCalculating"));
            else if (!search.IsCompletedSuccessfully || search.Result < 0) DrawNotice(Text("Failed"));
            else
            {
                int found = search.Result;
                UiSharedService.TextWrapped(Text("Cleanup.PruneFound", found, _pruneDays));
                if (found > 0 && DrawGuardedCapsule(Text("Cleanup.PruneExecute", found) + "##prune", FontAwesomeIcon.UserMinus, ctrl,
                        Text("Cleanup.PruneExecuteTooltip", found) + ctrlHint))
                {
                    _pruneTask = _apiController.GroupPrune(new(GroupFullInfo.Group), _pruneDays, execute: true);
                    _pruneTestTask = null;
                }
            }
        }

        if (_pruneTask is not { } prune) return;
        if (!prune.IsCompleted) DrawNotice(Text("Cleanup.Pruning"));
        else if (!prune.IsCompletedSuccessfully || prune.Result < 0) DrawNotice(Text("Failed"));
        else UiSharedService.TextWrapped(Text("Cleanup.PrunedResult", prune.Result));
    }

    private void DrawInvitesPage()
    {
        UiSharedService.BeginSectionCard(Text("Invites.EntryTitle"), FontAwesomeIcon.DoorOpen);
        var permissions = ShownPermissions;
        if (DrawToggleRow("acceptmembers", Text("Invites.Accept"), !permissions.IsDisableInvites(), out bool accept, Text("Invites.AcceptHint")))
        {
            permissions.SetDisableInvites(!accept);
            SendPermissions(permissions);
        }

        UiSharedService.BeginSectionCard(Text("Invites.CodesTitle"), FontAwesomeIcon.Envelope);
        DrawHint(Text("Invites.Description"));
        using (ImRaii.Disabled(_singleInviteTask != null))
        {
            if (CapsuleButton.DrawInline(Text("Invites.Single"), FontAwesomeIcon.Copy))
            {
                _inviteMessage = null;
                _singleInviteTask = _apiController.GroupCreateTempInvite(new(GroupFullInfo.Group), 1);
            }
        }
        UiSharedService.AttachToolTip(Text("Invites.SingleTooltip"));

        ImGui.SetNextItemWidth(60f * ImGuiHelpers.GlobalScale);
        ImGui.InputInt("##amountofinvites", ref _multiInvites, 0);
        if (!ImGui.IsItemActive()) _multiInvites = Math.Clamp(_multiInvites, 2, 100);
        ImGui.SameLine();
        using (ImRaii.Disabled(_multiInvites is < 2 or > 100 || _multiInviteTask != null))
        {
            if (CapsuleButton.DrawInline(Text("Invites.Multi", _multiInvites) + "##multi", FontAwesomeIcon.Plus))
            {
                _inviteMessage = null;
                _multiInviteTask = _apiController.GroupCreateTempInvite(new(GroupFullInfo.Group), _multiInvites);
            }
        }
        DrawNotice(_inviteMessage);

        if (_oneTimeInvites.Count > 0)
        {
            var invites = string.Join(Environment.NewLine, _oneTimeInvites);
            ImGui.TextUnformatted(Text("Invites.GeneratedLabel"));
            ImGui.InputTextMultiline("##generatedinvites", ref invites, 5000, new Vector2(-1, 90f * ImGuiHelpers.GlobalScale), ImGuiInputTextFlags.ReadOnly);
            if (CapsuleButton.DrawInline(Text("Invites.Copy"), FontAwesomeIcon.Copy)) ImGui.SetClipboardText(invites);
        }

        if (!IsOwner) return;

        UiSharedService.BeginSectionCard(Text("Owner.PasswordTitle"), FontAwesomeIcon.Lock);
        DrawHint(Text("Owner.ChangePasswordTooltip"));
        var changeLabel = Text("Owner.ChangePassword");
        if (DrawFieldWithCapsule("##changepw", Text("Owner.PasswordPlaceholder"), ref _newPassword, changeLabel,
                _newPassword.Length >= 10 && _passwordChangeTask == null))
        {
            _passwordMessage = null;
            _passwordChangeTask = _apiController.GroupChangePassword(new GroupPasswordDto(GroupFullInfo.Group, _newPassword));
            _newPassword = string.Empty;
        }
        DrawNotice(_passwordMessage);
    }

    private static bool DrawFieldWithCapsule(string id, string placeholder, ref string value, string label, bool enabled)
    {
        ImGui.SetNextItemWidth(MathF.Max(80f * ImGuiHelpers.GlobalScale,
            ImGui.GetContentRegionAvail().X - CapsuleButton.MeasureWidth(label) - ImGui.GetStyle().ItemSpacing.X));
        ImGui.InputTextWithHint(id, placeholder, ref value, 50);
        ImGui.SameLine();
        using (ImRaii.Disabled(!enabled))
            return CapsuleButton.DrawInline(label) && enabled;
    }

    private GroupPermissions ShownPermissions
    {
        get
        {
            if (_pendingPermissions is not { } pending) return GroupFullInfo.GroupPermissions;
            if (!_permissionsTask.IsCompleted) _pendingPermissionsTick = Environment.TickCount64;
            if (Environment.TickCount64 - _pendingPermissionsTick < PendingPermissionsMs) return pending;
            _pendingPermissions = null;
            return GroupFullInfo.GroupPermissions;
        }
    }

    private void SendPermissions(GroupPermissions permissions)
    {
        _pendingPermissions = permissions;
        _pendingPermissionsTick = Environment.TickCount64;
        _permissionsTask = SendPermissionsAsync(_permissionsTask, permissions);
    }

    private async Task SendPermissionsAsync(Task previous, GroupPermissions permissions)
    {
        await previous.ConfigureAwait(false);
        await RunServerCallAsync(() => _apiController.GroupChangeGroupPermissionState(new(GroupFullInfo.Group, permissions))).ConfigureAwait(false);
    }

    private void DrawAutoDetectPage()
    {
        if (!_autoDetectStateInitialized && !_autoDetectStateLoading)
        {
            _autoDetectStateInitialized = true;
            _autoDetectStateLoading = true;
            _ = EnsureAutoDetectStateAsync();
        }

        bool busy = _autoDetectToggleInFlight || _autoDetectStateLoading;
        if (!_autoDetectStateKnown)
        {
            if (_autoDetectStateLoading) DrawHint(Text("AutoDetect.Loading"));
            DrawNotice(_autoDetectMessage);
            using var disabled = ImRaii.Disabled(busy);
            if (CapsuleButton.DrawInline(Text("AutoDetect.Refresh"), FontAwesomeIcon.Sync)) ReloadAutoDetectState();
            return;
        }

        UiSharedService.BeginSectionCard(Text("AutoDetect.VisibilityTitle"), FontAwesomeIcon.BroadcastTower);
        UiSharedService.ColorTextWrapped(Text(AutoDetectStatusKey()),
            _autoDetectVisible ? UiSharedService.ThemeSuccess : ImGuiColors.DalamudGrey);
        using (ImRaii.Disabled(busy))
        {
            if (DrawToggleRow("autodetect", Text("AutoDetect.CheckboxLabel"), _autoDetectDesiredVisibility, out bool visible, Text("AutoDetect.CheckboxHelp")))
                _autoDetectDesiredVisibility = visible;
        }
        if (_autoDetectPasswordDisabled && _autoDetectVisible) DrawNotice(Text("AutoDetect.PasswordDisabled"));

        if (_autoDetectDesiredVisibility)
        {
            UiSharedService.BeginSectionCard(Text("AutoDetect.WhenTitle"), FontAwesomeIcon.Clock);
            using (ImRaii.Disabled(busy)) DrawAutoDetectSchedule();
        }
        UiSharedService.EndSectionCard();

        if (_autoDetectStateLoading) DrawHint(Text("AutoDetect.Loading"));
        DrawNotice(_autoDetectMessage);

        if (HasAutoDetectChanges())
        {
            bool sameTime = _adStartHour == _adEndHour && _adStartMinute == _adEndMinute;
            bool canSave = !_autoDetectDesiredVisibility || _adMode != AutoDetectMode.Recurring
                || (Array.Exists(_adWeekdays, day => day) && !sameTime);
            var answer = DrawSaveBar("autodetectsave", canSave, busy);
            if (answer == true) _ = SubmitAutoDetectAsync();
            else if (answer == false) ReloadAutoDetectState();
            return;
        }

        using (ImRaii.Disabled(busy))
        {
            if (_autoDetectVisible && _adMode == AutoDetectMode.Duration)
            {
                if (CapsuleButton.DrawInline(Text("AutoDetect.Renew", _adDurationHours) + "##renew", FontAwesomeIcon.Redo)) _ = SubmitAutoDetectAsync();
                ImGui.SameLine();
            }
            if (CapsuleButton.DrawInline(Text("AutoDetect.Refresh"), FontAwesomeIcon.Sync)) ReloadAutoDetectState();
        }
    }

    private string AutoDetectStatusKey()
    {
        if (_autoDetectVisible) return "AutoDetect.Status.Active";
        return _savedVisibility ? "AutoDetect.Status.Scheduled" : "AutoDetect.Status.Inactive";
    }

    private void ReloadAutoDetectState()
    {
        _autoDetectStateLoading = true;
        _autoDetectMessage = null;
        _ = EnsureAutoDetectStateAsync(true);
    }

    private void DrawAutoDetectSchedule()
    {
        var modes = new[] { AutoDetectMode.Fulltime, AutoDetectMode.Duration, AutoDetectMode.Recurring };
        int mode = Math.Max(0, Array.IndexOf(modes, _adMode));
        if (GroupPanel.DrawSegmented("##admode",
                [Text("AutoDetect.Fulltime"), Text("AutoDetect.Duration"), Text("AutoDetect.Recurring")], ref mode,
                [Text("AutoDetect.FulltimeHelp"), Text("AutoDetect.DurationModeHelp"), Text("AutoDetect.RecurringHelp")]))
            _adMode = modes[mode];
        ImGuiHelpers.ScaledDummy(2f);

        if (_adMode == AutoDetectMode.Fulltime)
        {
            DrawHint(Text("AutoDetect.FulltimeHelp"));
            return;
        }

        if (_adMode == AutoDetectMode.Duration)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(Text("AutoDetect.DurationHours"));
            ImGui.SameLine();
            ImGui.SetNextItemWidth(60f * ImGuiHelpers.GlobalScale);
            ImGui.InputInt("##adduration", ref _adDurationHours, 0);
            if (!ImGui.IsItemActive()) _adDurationHours = Math.Clamp(_adDurationHours, 1, 240);
            DrawHint(Text("AutoDetect.DurationHelp"));
            return;
        }

        for (int i = 0; i < _adWeekdays.Length; i++)
        {
            if (i > 0) CapsuleButton.ContinueRow(40f * ImGuiHelpers.GlobalScale);
            if (DrawDayButton(i, Text("AutoDetect.Weekday." + WeekdayKeys[i]), _adWeekdays[i])) _adWeekdays[i] = !_adWeekdays[i];
        }
        if (!Array.Exists(_adWeekdays, day => day)) DrawNotice(Text("AutoDetect.Status.NoWeekdays"));

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Text("AutoDetect.From"));
        ImGui.SameLine();
        DrawTimeInput("##adstart", ref _adStartHour, ref _adStartMinute);
        ImGui.SameLine();
        ImGui.TextUnformatted(Text("AutoDetect.To"));
        ImGui.SameLine();
        DrawTimeInput("##adend", ref _adEndHour, ref _adEndMinute);
        if (_adStartHour == _adEndHour && _adStartMinute == _adEndMinute) DrawNotice(Text("AutoDetect.SameTime"));
        DrawHint(Text("AutoDetect.TimeRangeHelp", _adTimeZone));
    }

    private static bool DrawDayButton(int index, string label, bool selected)
    {
        var size = new Vector2(40f * ImGuiHelpers.GlobalScale, ImGui.GetFrameHeight());
        var min = ImGui.GetCursorScreenPos();
        using var id = ImRaii.PushId(index);
        bool clicked = ImGui.InvisibleButton("##day", size);
        bool hovered = ImGui.IsItemHovered();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        Vector4 fill = selected ? UiSharedService.AccentColor : UiSharedService.ThemeFrameBg;
        if (hovered && !selected) fill = UiSharedService.ThemeFrameBgHovered;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, min + size, ImGui.GetColorU32(fill), UiSharedService.RadiusControl * ImGuiHelpers.GlobalScale);
        drawList.AddText(min + (size - ImGui.CalcTextSize(label)) / 2f,
            ImGui.GetColorU32(selected ? UiSharedService.ThemeNavTextActive : UiSharedService.ThemeNavText), label);
        return clicked;
    }

    private void DrawTimeInput(string id, ref int hour, ref int minute)
    {
        bool editing = _timeEdits.TryGetValue(id, out var typed);
        var text = typed ?? $"{hour:00}:{minute:00}";
        ImGui.SetNextItemWidth(56f * ImGuiHelpers.GlobalScale);
        ImGui.InputText(id, ref text, 5);
        if (ImGui.IsItemActive())
        {
            _timeEdits[id] = text;
            return;
        }
        if (!editing) return;
        _timeEdits.Remove(id);
        if (TryParseTime(text, out int newHour, out int newMinute)) (hour, minute) = (newHour, newMinute);
    }

    internal static bool TryParseTime(string text, out int hour, out int minute)
    {
        minute = 0;
        var trimmed = text.Trim();
        if (trimmed.Length is 3 or 4 && trimmed.All(char.IsAsciiDigit)) trimmed = trimmed.Insert(trimmed.Length - 2, ":");
        var parts = trimmed.Split([':', 'h', 'H'], 2);
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hour) || hour > 23) return false;
        return parts.Length == 1 || parts[1].Length == 0
            || (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minute) && minute <= 59);
    }

    private void DrawSlotsPage()
    {
        if (_selectedSlot != null)
        {
            DrawSlotEditor(_selectedSlot);
            return;
        }

        UiSharedService.BeginSectionCard(Text("Page.Slots"), FontAwesomeIcon.MapMarkerAlt);
        DrawHint(Text("Slot.Description"));
        DrawHint(Text("Slot.AutoLeaveWarning"));
        ImGuiHelpers.ScaledDummy(2f);

        var slots = _slots;
        if (_slotLoading) DrawHint(Text("Slot.Loading"));
        else if (_slotLoadFailed) DrawNotice(Text("ListFailed"));
        else if (slots.Count == 0) DrawHint(Text("Slot.Empty"));
        else DrawSlotTable(slots);

        bool add = CapsuleButton.DrawInline(Text("Slot.AddButton"), FontAwesomeIcon.Plus);
        ImGui.SameLine();
        using (ImRaii.Disabled(_slotLoading))
        {
            if (CapsuleButton.DrawInline(Text("Bans.Refresh"), FontAwesomeIcon.Sync)) _ = LoadSlotData();
        }
        if (add) BeginSlotEdit(new SlotInfoResponseDto { SlotId = Guid.Empty });
    }

    private void DrawSlotTable(List<SlotInfoResponseDto> slots)
    {
        bool ctrl = UiSharedService.CtrlPressed();
        float buttonsWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Edit).X
            + _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Trash).X + ImGui.GetStyle().ItemSpacing.X;
        using var table = ImRaii.Table("slots", 2, ImGuiTableFlags.BordersInnerH);
        if (!table) return;

        ImGui.TableSetupColumn("place", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("actions", ImGuiTableColumnFlags.WidthFixed, buttonsWidth);
        foreach (var slot in slots)
        {
            using var rowId = ImRaii.PushId(slot.SlotId.ToString());
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(slot.SlotName);
            if (!string.IsNullOrEmpty(slot.SlotDescription)) UiSharedService.TextWrapped(slot.SlotDescription);
            DrawHint(slot.Location == null ? Text("Slot.NoLocation") : DescribeLocation(slot.Location));

            ImGui.TableNextColumn();
            if (_uiSharedService.IconButton(FontAwesomeIcon.Edit)) BeginSlotEdit(slot);
            UiSharedService.AttachToolTip(Text("Slot.EditTooltip"));
            ImGui.SameLine();
            bool delete;
            using (ImRaii.Disabled(!ctrl))
            using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.ThemeDestructive))
                delete = _uiSharedService.IconButton(FontAwesomeIcon.Trash);
            UiSharedService.AttachToolTip(Text("Slot.DeleteTooltip") + UiSharedService.TooltipSeparator + Text("Cleanup.CtrlHint"));
            if (delete && ctrl) _ = RunServerCallAsync(() => DeleteSlotAsync(slot.SlotId));
        }
    }

    private string DescribeLocation(SlotLocationDto location)
    {
        string world = _dalamudUtilService.WorldData.Value.TryGetValue((ushort)location.ServerId, out var worldName)
            ? worldName : location.ServerId.ToString(CultureInfo.InvariantCulture);
        string territory = _dalamudUtilService.TerritoryData.Value.TryGetValue(location.TerritoryId, out var territoryName)
            ? territoryName : location.TerritoryId.ToString(CultureInfo.InvariantCulture);
        // Un appartement est enregistré sous un numéro de parcelle fictif, à partir de 100.
        if (location.PlotId >= 100) return Text("Slot.ApartmentPlace", world, territory, location.WardId, location.Radius);
        return Text("Slot.Place", world, territory, location.WardId, location.PlotId, location.Radius);
    }

    private void BeginSlotEdit(SlotInfoResponseDto slot)
    {
        _selectedSlot = slot;
        _slotName = slot.SlotName;
        _slotDescription = slot.SlotDescription ?? string.Empty;
        _slotServerId = slot.Location?.ServerId ?? 0;
        _slotTerritoryId = slot.Location?.TerritoryId ?? 0;
        _slotDivisionId = slot.Location?.DivisionId ?? 0;
        _slotWardId = slot.Location?.WardId ?? 0;
        _slotPlotId = slot.Location?.PlotId ?? 0;
        _slotX = slot.Location?.X ?? 0;
        _slotY = slot.Location?.Y ?? 0;
        _slotZ = slot.Location?.Z ?? 0;
    }

    private void DrawSlotEditor(SlotInfoResponseDto slot)
    {
        UiSharedService.BeginSectionCard(slot.SlotId == Guid.Empty ? Text("Slot.AddingNew") : Text("Slot.Editing"), FontAwesomeIcon.MapMarkerAlt);
        ImGui.TextUnformatted(Text("Slot.Name"));
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##slotname", ref _slotName, 100);
        DrawHint(Text("Slot.NameHelp"));
        ImGui.TextUnformatted(Text("Slot.SlotDescription"));
        ImGui.InputTextMultiline("##slotdesc", ref _slotDescription, 500, new Vector2(-1, 60f * ImGuiHelpers.GlobalScale));
        DrawHint(Text("Slot.SlotDescriptionHelp"));

        UiSharedService.BeginSectionCard(Text("Slot.Step1Outside"), FontAwesomeIcon.Building);
        DrawHint(Text("Slot.GetOutsidePosHelp"));
        if (CapsuleButton.DrawInline(Text("Slot.GetOutsidePos"), FontAwesomeIcon.MapMarkerAlt)) CaptureOutsidePosition();
        var plotCenter = _dalamudUtilService.GetPlotCenter(_slotTerritoryId, _slotPlotId);
        var position = plotCenter ?? new Vector3(_slotX, _slotY, _slotZ);
        DrawHint(Text(plotCenter == null ? "Slot.LocationCoords" : "Slot.LocationCoords.Plot", position.X, position.Y, position.Z));

        UiSharedService.BeginSectionCard(Text("Slot.Step2Inside"), FontAwesomeIcon.Home);
        bool inHousingMode = _dalamudUtilService.IsInHousingMode;
        if (inHousingMode) DrawHint(Text("Slot.GetHousingInfoHelp"));
        else DrawNotice(Text("Slot.MustBeInHousingEditMode"));
        using (ImRaii.Disabled(!inHousingMode))
        {
            if (CapsuleButton.DrawInline(Text("Slot.GetHousingInfo"), FontAwesomeIcon.Home)) CaptureHousing();
        }
        if (_slotServerId != 0) DrawHint(Text("Slot.HousingSummary", _slotServerId, _slotTerritoryId, _slotWardId, _slotPlotId));

        var houseSize = _dalamudUtilService.GetHouseSize(_slotTerritoryId, _slotPlotId);
        float radius = SlotRadiusOf(houseSize);
        ImGui.TextUnformatted(Text(houseSize switch
        {
            HouseSize.Small => "Slot.Radius.Small",
            HouseSize.Medium => "Slot.Radius.Medium",
            HouseSize.Large => "Slot.Radius.Large",
            _ => "Slot.Radius.Unknown",
        }, radius));
        _uiSharedService.DrawHelpText(Text("Slot.RadiusHelp"));
        UiSharedService.EndSectionCard();

        bool hasPlace = _slotServerId != 0 && _slotTerritoryId != 0 && _slotWardId != 0 && position != Vector3.Zero;
        if (!hasPlace) DrawHint(Text("Slot.PlaceMissing"));
        using (ImRaii.Disabled(_slotSaving))
        {
            if (CapsuleButton.DrawInline(Text("Cancel"))) _selectedSlot = null;
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_slotSaving || !hasPlace || string.IsNullOrWhiteSpace(_slotName)))
        {
            if (CapsuleButton.DrawInline(Text("Save"), FontAwesomeIcon.Check, CapsuleButtonRole.Confirm))
                _ = SaveSlotAsync(BuildSlotRequest(slot.SlotId, position, radius));
        }
    }

    private void CaptureOutsidePosition()
    {
        var player = _dalamudUtilService.GetPlayerCharacter();
        if (player == null) return;
        _slotX = player.Position.X;
        _slotY = player.Position.Y;
        _slotZ = player.Position.Z;
        var mapData = _dalamudUtilService.GetMapData();
        _slotTerritoryId = mapData.TerritoryId;
        _slotServerId = mapData.ServerId;
        _logger.LogInformation("Captured outside position: {x}, {y}, {z} on Territory {t}", _slotX, _slotY, _slotZ, _slotTerritoryId);
    }

    private void CaptureHousing()
    {
        var mapData = _dalamudUtilService.GetMapData();
        _slotServerId = mapData.ServerId;
        _slotDivisionId = mapData.DivisionId;
        _slotWardId = mapData.WardId;
        _slotPlotId = mapData.HouseId;
        var district = HousingDistricts.OutdoorTerritoryOf(mapData.TerritoryId);
        if (HousingDistricts.LandSetOf(district) != null) _slotTerritoryId = district;
        _logger.LogInformation("Captured housing info: S:{s} T:{t} D:{d} W:{w} P:{p}", _slotServerId, _slotTerritoryId, _slotDivisionId, _slotWardId, _slotPlotId);
    }

    private static float SlotRadiusOf(HouseSize? size) => size switch
    {
        HouseSize.Large => 30f,
        HouseSize.Medium => 25f,
        _ => 20f,
    };

    private void DrawProfilePage()
    {
        if (!_profileLoaded && !_profileLoading && !_profileLoadFailed)
        {
            _profileLoading = true;
            _ = LoadGroupProfileAsync();
        }

        DrawNotice(_profileMessage);
        if (_profileLoading)
        {
            DrawHint(Text("Profile.Loading"));
            return;
        }
        if (_profileLoadFailed)
        {
            if (CapsuleButton.DrawInline(Text("Profile.Retry"), FontAwesomeIcon.Sync))
            {
                _profileLoadFailed = false;
                _profileMessage = null;
            }
            return;
        }

        RefreshOutdatedProfile();
        ReceiveProfileUpdate();
        if (_profileChangedElsewhere) DrawNotice(Text("Profile.ChangedElsewhere"));
        if (_profileContentHidden) DrawNotice(Text("Profile.HiddenContent"));
        using var locked = ImRaii.Disabled(_profileSaving);

        UiSharedService.BeginSectionCard(Text("Profile.ImagesTitle"), FontAwesomeIcon.Image);
        DrawProfileImages();

        UiSharedService.BeginSectionCard(Text("Profile.PresentationTitle"), FontAwesomeIcon.AlignLeft);
        ImGui.TextUnformatted(Text("Profile.Description"));
        ResizableTextArea.Draw("##profile_desc", ref _profileDescription, 1500, 80f);
        ImGui.TextUnformatted(Text("Profile.Tags"));
        DrawProfileTags();

        UiSharedService.BeginSectionCard(Text("Profile.DiscoveryTitle"), FontAwesomeIcon.Eye);
        if (DrawToggleRow("profilevisible", Text("Profile.Visible"), !_profileDisabled, out bool shown, Text("Profile.VisibleHint")))
            _profileDisabled = !shown;
        if (DrawToggleRow("profilensfw", Text("Profile.NSFW"), _profileNsfw, out bool nsfw, Text("Profile.NSFWHelp")))
            _profileNsfw = nsfw;
        UiSharedService.EndSectionCard();

        if (CapsuleButton.DrawInline(Text("Profile.Preview"), FontAwesomeIcon.Eye)) _showProfilePreview = true;
        if ((DateTime.UtcNow - _profileSaveConfirmTime).TotalSeconds < 4)
        {
            ImGui.SameLine();
            UiSharedService.ColorText(Text("Profile.Saved"), UiSharedService.ThemeSuccess);
        }

        if (!HasProfileUnsavedChanges()) return;
        var answer = DrawSaveBar("profilesave", canSave: !_profileOutdated && !_profileRefreshing, _profileSaving);
        if (answer == true) _ = SaveGroupProfileAsync();
        else if (answer == false) _ = RestoreProfileAsync();
    }

    private void DrawProfileImages()
    {
        float scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        float rounding = 10f * scale;
        float width = MathF.Min(ImGui.GetContentRegionAvail().X, 480f * scale);
        var bannerSize = new Vector2(width, width * 260f / 840f);
        float portraitSize = 64f * scale;
        var min = ImGui.GetCursorScreenPos();

        ImGui.Dummy(bannerSize with { Y = bannerSize.Y + portraitSize / 2f });
        DrawRoundedImage(drawList, _bannerImageBytes.Length > 0 ? _bannerTexture : null, min, bannerSize, rounding, Text("Profile.NoBanner"));

        var portraitMin = min + new Vector2(12f * scale, bannerSize.Y - portraitSize / 2f);
        drawList.AddRectFilled(portraitMin, portraitMin + new Vector2(portraitSize), ImGui.GetColorU32(UiSharedService.ThemeWindowBg), rounding);
        DrawRoundedImage(drawList, _profileImageBytes.Length > 0 ? _profileTexture : null, portraitMin, new Vector2(portraitSize), rounding,
            UiSharedService.GetInitials(GroupFullInfo.GroupAliasOrGID));
        var border = ColorSwatchPicker.TryParse(_profileBorderColor, out var chosen) ? chosen : UiSharedService.AccentColor;
        drawList.AddRect(portraitMin, portraitMin + new Vector2(portraitSize), ImGui.GetColorU32(border), rounding, ImDrawFlags.None, 2f * scale);
        ImGuiHelpers.ScaledDummy(2f);

        DrawImageButtons("portrait", Text("Profile.UploadImage"), Text("Profile.ClearImage"), _profileImageBytes.Length > 0, SetProfileImage);
        DrawImageButtons("banner", Text("Profile.UploadBanner"), Text("Profile.ClearBanner"), _bannerImageBytes.Length > 0, SetBannerImage);
        DrawHint(Text("Profile.ImageHint"));

        ImGui.TextUnformatted(Loc.Get("Syncshell.Cards.BorderColor"));
        ColorSwatchPicker.Draw("syncshellBorderColor", ref _profileBorderColor, UiSharedService.AccentColor);
    }

    private static void DrawRoundedImage(ImDrawListPtr drawList, Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap? texture,
        Vector2 min, Vector2 size, float rounding, string placeholder)
    {
        if (texture != null)
        {
            drawList.AddImageRounded(texture.Handle, min, min + size, Vector2.Zero, Vector2.One, ImGui.GetColorU32(Vector4.One), rounding);
            return;
        }
        drawList.AddRectFilled(min, min + size, ImGui.GetColorU32(UiSharedService.ThemeFrameBg), rounding);
        drawList.AddText(min + (size - ImGui.CalcTextSize(placeholder)) / 2f, ImGui.GetColorU32(UiSharedService.ThemeNavText), placeholder);
    }

    private void DrawImageButtons(string id, string uploadLabel, string clearLabel, bool hasImage, Action<byte[], Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap?> apply)
    {
        using var pushId = ImRaii.PushId(id);
        if (CapsuleButton.DrawInline(uploadLabel, FontAwesomeIcon.Upload))
        {
            _fileDialogManager.OpenFileDialog(uploadLabel, Text("Profile.ImageFilter") + "{.png,.jpg,.jpeg}", (success, path) =>
            {
                if (success) _ = LoadPickedImageAsync(path, apply);
            });
        }
        if (!hasImage) return;
        CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(clearLabel, FontAwesomeIcon.Trash));
        if (CapsuleButton.DrawInline(clearLabel, FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive)) apply([], null);
    }

    private void DrawProfileTags()
    {
        int removed = -1;
        for (int i = 0; i < _profileTags.Count; i++)
        {
            using var tagId = ImRaii.PushId(i);
            if (i > 0) CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(_profileTags[i], FontAwesomeIcon.Times));
            if (CapsuleButton.DrawInline(_profileTags[i] + "##tag", FontAwesomeIcon.Times)) removed = i;
            UiSharedService.AttachToolTip(Text("Profile.RemoveTag"));
        }
        if (removed >= 0) _profileTags.RemoveAt(removed);

        var addLabel = Text("Profile.AddTag");
        ImGui.SetNextItemWidth(MathF.Min(200f * ImGuiHelpers.GlobalScale,
            MathF.Max(80f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - CapsuleButton.MeasureWidth(addLabel, FontAwesomeIcon.Plus) - ImGui.GetStyle().ItemSpacing.X)));
        bool submitted = ImGui.InputText("##new_tag", ref _newTag, 50, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        var tag = _newTag.Trim();
        bool canAdd = tag.Length > 0 && _profileTags.Count < MaxTags;
        using (ImRaii.Disabled(!canAdd))
            submitted |= CapsuleButton.DrawInline(addLabel, FontAwesomeIcon.Plus);
        if (!submitted || !canAdd) return;
        _profileTags.Add(tag);
        _newTag = string.Empty;
    }

    private void DrawSettingsPage()
    {
        if (IsOwner)
        {
            UiSharedService.BeginSectionCard(Text("Owner.NameTitle"), FontAwesomeIcon.Pen);
            DrawHint(Text("Owner.RenameTooltip"));
            var alias = _newAlias.Trim();
            bool canRename = alias.Length > 0 && !string.Equals(alias, GroupFullInfo.GroupAlias, StringComparison.Ordinal) && _aliasChangeTask == null;
            if (DrawFieldWithCapsule("##changealias", Text("Owner.AliasPlaceholder"), ref _newAlias, Text("Owner.Rename"), canRename))
            {
                // Le libellé demandé est capturé maintenant : la notification part quand
                // le serveur répond, et le champ de saisie aura pu changer d'ici là.
                _pendingAlias = alias;
                _aliasChangeSuccess = true;
                _aliasChangeTask = _apiController.GroupChangeAlias(new GroupAliasDto(GroupFullInfo.Group, alias));
            }
            if (!_aliasChangeSuccess) DrawNotice(Text("Owner.RenameFailed"));
        }

        UiSharedService.BeginSectionCard(Text("Permissions.Title"), FontAwesomeIcon.Sync);
        DrawHint(Text("Permissions.Hint"));
        var permissions = ShownPermissions;
        if (DrawToggleRow("sounds", Text("Permissions.Sound"), !permissions.IsDisableSounds(), out bool sounds))
        {
            permissions.SetDisableSounds(!sounds);
            SendPermissions(permissions);
        }
        if (DrawToggleRow("animations", Text("Permissions.Animation"), !permissions.IsDisableAnimations(), out bool animations))
        {
            permissions.SetDisableAnimations(!animations);
            SendPermissions(permissions);
        }
        if (DrawToggleRow("vfx", Text("Permissions.Vfx"), !permissions.IsDisableVFX(), out bool vfx))
        {
            permissions.SetDisableVFX(!vfx);
            SendPermissions(permissions);
        }

        UiSharedService.BeginSectionCard(Text("Tab.Capacity"), FontAwesomeIcon.Users);
        DrawCapacity();

        if (!IsOwner) return;
        UiSharedService.BeginSectionCard(Text("Owner.DeleteTitle"), FontAwesomeIcon.Trash);
        DrawHint(Text("Owner.DeleteHint"));
        if (DrawGuardedCapsule(Text("Owner.DeleteSyncshell"), FontAwesomeIcon.Trash,
                UiSharedService.CtrlPressed() && UiSharedService.ShiftPressed(), Text("Owner.DeleteTooltip")))
        {
            IsOpen = false;
            _ = RunServerCallAsync(() => _apiController.GroupDelete(new(GroupFullInfo.Group)));
        }
    }

    private void DrawCapacity()
    {
        // Le plafond annoncé par le serveur peut être plus bas que la capacité déjà accordée.
        int serverCap = Math.Max(_apiController.ServerInfo.MaxGroupUserCount, GroupFullInfo.MaxUserCount);
        int members = MemberCount;
        int minimum = Math.Min(members, serverCap);
        if (_knownCapacity != GroupFullInfo.MaxUserCount) _desiredCapacity = _knownCapacity = GroupFullInfo.MaxUserCount;

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Text("Capacity.Label"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(70f * ImGuiHelpers.GlobalScale);
        ImGui.InputInt("##capacity_input", ref _desiredCapacity, 0);
        if (!ImGui.IsItemActive()) _desiredCapacity = Math.Clamp(_desiredCapacity, minimum, serverCap);
        ImGui.SameLine();
        bool canApply = _capacityTask == null && _desiredCapacity != GroupFullInfo.MaxUserCount
            && _desiredCapacity >= minimum && _desiredCapacity <= serverCap;
        using (ImRaii.Disabled(!canApply))
        {
            if (CapsuleButton.DrawInline(Text("Capacity.Apply")) && canApply)
            {
                _capacityMessage = null;
                _capacityTask = _apiController.GroupSetMaxUserCount(new(GroupFullInfo.Group), _desiredCapacity);
            }
        }
        DrawHint(Text("Capacity.Help", minimum, serverCap));
        DrawNotice(_capacityTask != null ? Text("Capacity.Busy") : _capacityMessage);
    }
}
