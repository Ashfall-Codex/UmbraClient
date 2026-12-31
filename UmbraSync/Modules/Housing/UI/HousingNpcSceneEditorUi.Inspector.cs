using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.UI;
using UmbraSync.UI.Components;
using NpcPoseCatalog = UmbraSync.Modules.Housing.Services.NpcPoseCatalog;

namespace UmbraSync.Modules.Housing.UI;

public sealed partial class HousingNpcSceneEditorUi
{
    private const string LookMenuId = "##lookMenu";
    private const string ActionMenuId = "##actionMenu";
    private const int MaxTimelineResults = 200;
    private const float AngleStep = 5f;
    private const float ChoiceWidth = 210f;
    private const float NumberWidth = 80f;
    private const float PositionWidth = 220f;

    private readonly HashSet<uint> _badIcons = [];
    private List<(ushort Id, string Name, uint Icon)>? _emotes;
    private Dictionary<ushort, string>? _emoteNames;
    private List<(ushort Id, string Key)>? _timelines;
    private string _emoteFilter = string.Empty;
    private string _timelineFilter = string.Empty;
    private int _tab;
    private int _openAction = -1;

    private void DrawInspector(SceneEdit edit, HousingNpcEntry entry)
    {
        if (!_isWide && CapsuleButton.Draw(Loc.Get("HousingNpc.Editor.AllNpcs"), FontAwesomeIcon.ChevronLeft))
        {
            _showsDetail = false;
            return;
        }

        ImGuiHelpers.ScaledDummy(2f);
        bool isChanged = false;
        string name = entry.DisplayName;
        using (UiSharedService.PushListZoom(TitleZoom))
        {
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.InputTextWithHint("##name", Loc.Get("HousingNpc.Editor.NpcName"), ref name, MaxNameLength))
            {
                entry.DisplayName = name;
                isChanged = true;
            }
        }

        UnderlineTabs.Draw("npcTabs", [Loc.Get("HousingNpc.Editor.Tab.Settings"), Loc.Get("HousingNpc.Editor.Tab.Sequence", entry.Actions.Count)],
            [FontAwesomeIcon.SlidersH, FontAwesomeIcon.ListOl], ref _tab);
        ImGuiHelpers.ScaledDummy(4f);

        isChanged |= _tab == 0 ? DrawSettings(edit, entry) : DrawSequence(edit, entry);
        if (isChanged) MarkChanged(edit, entry);
        ImGuiHelpers.ScaledDummy(8f);
    }

    private static void DrawGroup(string id, string? title, Action draw)
    {
        if (title != null) UiSharedService.ColorText(title, ImGuiColors.DalamudGrey);
        UiSharedService.DrawPlainCard(id, draw);
        ImGuiHelpers.ScaledDummy(4f);
    }

    private static void DrawDivider()
    {
        var start = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddLine(start, start with { X = start.X + UiSharedService.PlainCardRowWidth() },
            ImGui.GetColorU32(UiSharedService.ThemeSeparator), ImGuiHelpers.GlobalScale);
        ImGuiHelpers.ScaledDummy(2f);
    }

    private static void BeginRow(string label, float controlWidth, string? tooltip = null)
    {
        float width = UiSharedService.PlainCardRowWidth();
        controlWidth = MathF.Min(controlWidth, width);
        float left = ImGui.GetCursorPosX();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (tooltip != null) UiSharedService.AttachToolTip(tooltip);
        if (ImGui.CalcTextSize(label).X + ImGui.GetStyle().ItemSpacing.X + controlWidth <= width) ImGui.SameLine();
        ImGui.SetCursorPosX(left + width - controlWidth);
        ImGui.SetNextItemWidth(controlWidth);
    }

    private static bool DrawSwitchRow(string label, bool value, string? tooltip, Action<bool> set)
    {
        using var id = ImRaii.PushId(label);
        BeginRow(label, ToggleSwitch.MeasureWidth("##switch"), tooltip);
        bool isChanged = ToggleSwitch.Draw("##switch", ref value);
        if (tooltip != null) UiSharedService.AttachToolTip(tooltip);
        if (isChanged) set(value);
        return isChanged;
    }

    private static bool DrawSecondsRow(string label, float value, string? tooltip, Action<float> set) => DrawNumberRow(label, value, "%.1f s", tooltip, set);

    private static bool DrawNumberRow(string label, float value, string format, string? tooltip, Action<float> set)
    {
        using var id = ImRaii.PushId(label);
        BeginRow(label, NumberWidth * ImGuiHelpers.GlobalScale, tooltip);
        bool isChanged = ImGui.InputFloat("##number", ref value, 0f, 0f, format) && float.IsFinite(value);
        if (tooltip != null) UiSharedService.AttachToolTip(tooltip);
        if (isChanged) set(MathF.Max(0f, value));
        return isChanged;
    }

    private static bool DrawAngleRow(float radians, Action<float> set)
    {
        float degrees = MathF.Round(StageNpcTransform.WrapAngle(radians) * (180f / MathF.PI));
        BeginRow(Loc.Get("HousingNpc.Editor.Rotation"), PositionWidth * ImGuiHelpers.GlobalScale);
        ThemedSlider.AlignWithFramePaddedLabel();
        if (!ThemedSlider.Float("##angle", ref degrees, -180f, 180f, "%.0f°", AngleStep)) return false;
        set(degrees * (MathF.PI / 180f));
        return true;
    }

    private static bool DrawPositionRow(string label, string tooltip, Vector3 position, Action<Vector3> set)
    {
        BeginRow(label, PositionWidth * ImGuiHelpers.GlobalScale, tooltip);
        if (!ImGui.InputFloat3("##position", ref position, format: "%.2f") || !StageNpcTransform.IsFinite(position)) return false;
        set(position);
        return true;
    }

    private static void DrawButtonRow(string? label, string button, FontAwesomeIcon icon, string? blocked, string? tooltip, Action run)
    {
        BeginRow(label ?? string.Empty, CapsuleButton.MeasureWidth(button, icon), tooltip);
        using (ImRaii.Disabled(blocked != null))
        {
            if (CapsuleButton.DrawInline(button, icon) && blocked == null) run();
        }
        if ((blocked ?? tooltip) is { } text) UiSharedService.AttachToolTip(text);
    }

    private bool DrawSettings(SceneEdit edit, HousingNpcEntry entry)
    {
        bool isChanged = false;
        DrawGroup("placement", Loc.Get("HousingNpc.Editor.Group.Placement"), () =>
        {
            using (ImRaii.Disabled(edit.PlacementBlocked != null))
            {
                isChanged |= DrawPositionRow(Loc.Get("HousingNpc.Editor.Position"), Loc.Get("HousingNpc.Editor.PositionTip"), new Vector3(entry.X, entry.Y, entry.Z), p => (entry.X, entry.Y, entry.Z) = (p.X, p.Y, p.Z));
                DrawDivider();
                isChanged |= DrawAngleRow(entry.Rotation, angle => entry.Rotation = angle);
            }
            DrawDivider();
            DrawButtonRow(Loc.Get("HousingNpc.Editor.AtYourPosition"), Loc.Get("HousingNpc.Editor.PlaceHere"), FontAwesomeIcon.Crosshairs, edit.PlacementBlocked,
                Loc.Get("HousingNpc.Editor.PlaceHereTip"), () => _ = RunInBackgroundAsync(() => _service.MoveEntryToPlayerAsync(edit.Scene.Id, entry.Id)));
        });

        DrawGroup("pose", Loc.Get("HousingNpc.Editor.BasePose"), () =>
        {
            isChanged |= DrawBasePose(entry);
            DrawDivider();
            isChanged |= DrawPoseVariant(entry);
            DrawDivider();
            isChanged |= DrawSwitchRow(Loc.Get("HousingNpc.Editor.FacePlayer"), entry.FacePlayer, Loc.Get("HousingNpc.Editor.FacePlayerTip"), on => entry.FacePlayer = on);
        });

        DrawGroup("look", Loc.Get("HousingNpc.Editor.Group.Look"), () =>
        {
            DrawButtonRow(DescribeLook(entry), Loc.Get("HousingNpc.Editor.ChangeLook"), FontAwesomeIcon.Vest, null, null, () => ImGui.OpenPopup(LookMenuId));
            DrawMenu(LookMenuId, () => [Caption(Loc.Get("HousingNpc.Editor.ChangeLook.Keeps")), .. AppearanceChoices(edit, entry.Id)]);
            DrawDivider();
            isChanged |= DrawSwitchRow(Loc.Get("HousingNpc.Editor.HideWeapon"), entry.Appearance.HideWeapon, Loc.Get("HousingNpc.Editor.HideWeaponTip"), on => entry.Appearance.HideWeapon = on);
        });

        if (CapsuleButton.Draw(Loc.Get("HousingNpc.Editor.DeleteNpc"), FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive) && UiSharedService.CtrlPressed())
            RemoveEntry(edit, entry.Id);
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.DeleteTip"));
        return isChanged;
    }

    private static string DescribeLook(HousingNpcEntry entry) => entry.LiveData switch
    {
        null => Loc.Get("HousingNpc.Editor.Look.Base"),
        { } data when data.FileReplacements.Values.Any(files => files.Count > 0) => Loc.Get("HousingNpc.Editor.Look.Mods"),
        _ => Loc.Get("HousingNpc.Editor.Look.NoMods"),
    };

    private string DescribePose(HousingNpcEntry entry)
    {
        if (_poseCatalog.Find(entry.PoseKey) is { } variant) return PoseCategoryLabel(variant.Category);
        var pose = entry.Actions.OfType<NpcEmoteAction>().FirstOrDefault(a => a.StayInPose);
        return pose is { Emote: > 0 } ? EmoteName(pose.Emote) : PoseCategoryLabel(NpcPoseCatalog.PoseCategory.Standing);
    }

    private bool DrawBasePose(HousingNpcEntry entry)
    {
        var pose = entry.Actions.OfType<NpcEmoteAction>().FirstOrDefault(a => a.StayInPose);
        ushort current = pose?.Emote ?? 0;
        BeginRow(Loc.Get("HousingNpc.Editor.BasePose"), ChoiceWidth * ImGuiHelpers.GlobalScale, Loc.Get("HousingNpc.Editor.BasePoseTip"));
        ushort picked = DrawEmoteCombo("##basePose", current, Loc.Get("HousingNpc.Editor.BasePoseTip"));
        if (picked == current) return false;

        if (picked == 0) entry.Actions = [.. entry.Actions.Where(a => a != pose)];
        else if (pose == null) entry.Actions = [new NpcEmoteAction { Emote = picked, StayInPose = true }, .. entry.Actions];
        else pose.Emote = picked;
        _openAction = -1;
        return true;
    }

    private bool DrawPoseVariant(HousingNpcEntry entry)
    {
        var options = _poseCatalog.Options;
        var current = _poseCatalog.Find(entry.PoseKey);
        BeginRow(Loc.Get("HousingNpc.Editor.PoseVariant"), ChoiceWidth * ImGuiHelpers.GlobalScale, Loc.Get("HousingNpc.Editor.PoseVariantTip"));
        using var combo = UiSharedService.Combo("##poseVariant", current == null ? Loc.Get("HousingNpc.Editor.PoseVariantDefault") : PoseVariantLabel(current));
        if (!combo)
        {
            UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.PoseVariantTip"));
            return false;
        }

        bool isChanged = false;
        if (ImGui.Selectable(Loc.Get("HousingNpc.Editor.PoseVariantDefault"), current == null) && entry.PoseKey.Length > 0)
        {
            entry.PoseKey = string.Empty;
            isChanged = true;
        }

        NpcPoseCatalog.PoseCategory? section = null;
        foreach (var option in options)
        {
            if (section != option.Category)
            {
                ImGui.Separator();
                ImGui.TextColored(ImGuiColors.DalamudGrey, PoseCategoryLabel(option.Category));
                section = option.Category;
            }

            bool isSelected = string.Equals(entry.PoseKey, option.Key, StringComparison.Ordinal);
            if (!ImGui.Selectable(PoseNumberLabel(option) + "##" + option.Key, isSelected) || isSelected) continue;
            entry.PoseKey = option.Key;
            isChanged = true;
        }

        if (options.Count == 0) ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.PoseVariantEmpty"));
        return isChanged;
    }

    private static string PoseNumberLabel(NpcPoseCatalog.PoseOption option) => Loc.Get("HousingNpc.Editor.PoseVariantItem", option.Number);

    private static string PoseVariantLabel(NpcPoseCatalog.PoseOption option) => PoseCategoryLabel(option.Category) + " · " + PoseNumberLabel(option);

    private static string PoseCategoryLabel(NpcPoseCatalog.PoseCategory category) => category switch
    {
        NpcPoseCatalog.PoseCategory.Standing => Loc.Get("HousingNpc.Editor.PoseCatStanding"),
        NpcPoseCatalog.PoseCategory.WeaponDrawn => Loc.Get("HousingNpc.Editor.PoseCatWeaponDrawn"),
        NpcPoseCatalog.PoseCategory.Chair => Loc.Get("HousingNpc.Editor.PoseCatChair"),
        NpcPoseCatalog.PoseCategory.GroundSit => Loc.Get("HousingNpc.Editor.PoseCatGroundSit"),
        NpcPoseCatalog.PoseCategory.Lying => Loc.Get("HousingNpc.Editor.PoseCatLying"),
        _ => "?",
    };

    private bool DrawSequence(SceneEdit edit, HousingNpcEntry entry)
    {
        bool isChanged = false;
        DrawGroup("loop", null, () =>
        {
            isChanged |= DrawSwitchRow(Loc.Get("HousingNpc.Editor.LoopSeq"), entry.Looping, Loc.Get("HousingNpc.Editor.LoopSeqTip"), on => entry.Looping = on);
            if (!entry.Looping) return;
            DrawDivider();
            isChanged |= DrawSecondsRow(Loc.Get("HousingNpc.Editor.LoopDelay"), entry.LoopDelay, Loc.Get("HousingNpc.Editor.LoopDelayTip"), seconds => entry.LoopDelay = seconds);
        });

        if (entry.Actions.Count == 0) UiSharedService.ColorTextWrapped(Loc.Get("HousingNpc.Editor.NoAction"), ImGuiColors.DalamudGrey);
        else DrawGroup("actions", Loc.Get("HousingNpc.Editor.Group.Order"), () => isChanged |= DrawActions(edit, entry));

        if (CapsuleButton.Draw(Loc.Get("HousingNpc.Editor.AddAction"), FontAwesomeIcon.Plus)) ImGui.OpenPopup(ActionMenuId);
        DrawMenu(ActionMenuId, () => ActionChoices(edit, entry));
        return isChanged;
    }

    private bool DrawActions(SceneEdit edit, HousingNpcEntry entry)
    {
        var actions = entry.Actions;
        bool isChanged = false;
        int moved = -1, removed = -1, opened = _openAction;
        for (int i = 0; i < actions.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            if (i > 0) DrawDivider();
            if (DrawActionHeader(actions[i], i == _openAction)) opened = i == _openAction ? -1 : i;
            if (i != _openAction) continue;

            using var indent = ImRaii.PushIndent(28f * ImGuiHelpers.GlobalScale, false);
            isChanged |= DrawActionParams(edit, entry, i, actions[i]);
            var action = actions[i];
            isChanged |= DrawSwitchRow(Loc.Get("HousingNpc.Editor.ActionEnabled"), action.Enabled, Loc.Get("HousingNpc.Editor.ActionEnabledTip"), on => action.Enabled = on);

            if (DrawActionButton("HousingNpc.Editor.MoveUp", FontAwesomeIcon.ArrowUp, i > 0))
            {
                moved = i - 1;
                opened = i - 1;
            }
            ContinueActionRow("HousingNpc.Editor.MoveDown", FontAwesomeIcon.ArrowDown);
            if (DrawActionButton("HousingNpc.Editor.MoveDown", FontAwesomeIcon.ArrowDown, i < actions.Count - 1))
            {
                moved = i;
                opened = i + 1;
            }
            ContinueActionRow("HousingNpc.Editor.RemoveAction", FontAwesomeIcon.Trash);
            if (DrawActionButton("HousingNpc.Editor.RemoveAction", FontAwesomeIcon.Trash, true, CapsuleButtonRole.Destructive))
            {
                removed = i;
                opened = -1;
            }
        }

        _openAction = opened;
        if (moved >= 0) entry.Actions = Swapped(actions, moved);
        else if (removed >= 0) entry.Actions = [.. actions.Where((_, i) => i != removed)];
        return isChanged || moved >= 0 || removed >= 0;
    }

    private static void ContinueActionRow(string labelKey, FontAwesomeIcon icon)
        => CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(Loc.Get(labelKey), icon) + UiSharedService.PlainCardPadding.X);

    private static bool DrawActionButton(string labelKey, FontAwesomeIcon icon, bool isEnabled, CapsuleButtonRole role = CapsuleButtonRole.Normal)
    {
        using var disabled = ImRaii.Disabled(!isEnabled);
        return CapsuleButton.DrawInline(Loc.Get(labelKey), icon, role) && isEnabled;
    }

    private static List<NpcAction> Swapped(List<NpcAction> actions, int index)
    {
        List<NpcAction> swapped = [.. actions];
        (swapped[index], swapped[index + 1]) = (swapped[index + 1], swapped[index]);
        return swapped;
    }

    private bool DrawActionHeader(NpcAction action, bool isOpen)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float lineHeight = ImGui.GetTextLineHeight();
        var min = ImGui.GetCursorScreenPos();
        var size = new Vector2(UiSharedService.PlainCardRowWidth(), lineHeight * 2f + 8f * scale);
        bool isClicked = ImGui.InvisibleButton("##header", size);
        bool isHovered = ImGui.IsItemHovered();
        UiSharedService.ShowHandOnHover();

        var drawList = ImGui.GetWindowDrawList();
        if (isHovered) drawList.AddRectFilled(min, min + size, ImGui.GetColorU32(UiSharedService.ThemeFrameBgHovered), UiSharedService.RadiusControl * scale);

        var (icon, typeKey) = KindOf(action);
        var iconSize = UiSharedService.GetIconSize(icon);
        IconTile.DrawGlyph(_uiShared.IconFont, icon, min + new Vector2((24f * scale - iconSize.X) / 2f, (size.Y - iconSize.Y) / 2f),
            action.Enabled ? UiSharedService.ThemeAccentSoft : ImGuiColors.DalamudGrey3);

        var chevron = isOpen ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight;
        var chevronSize = UiSharedService.GetIconSize(chevron);
        IconTile.DrawGlyph(_uiShared.IconFont, chevron, min + new Vector2(size.X - chevronSize.X - 4f * scale, (size.Y - chevronSize.Y) / 2f), ImGuiColors.DalamudGrey);

        var text = min + new Vector2(28f * scale, 3f * scale);
        float textWidth = MathF.Max(20f * scale, size.X - 28f * scale - chevronSize.X - 12f * scale);
        string summary = action.Enabled ? DescribeAction(action) : Loc.Get("HousingNpc.Editor.Summary.Off");
        drawList.AddText(text, ImGui.GetColorU32(action.Enabled ? UiSharedService.ThemeNavTextActive : ImGuiColors.DalamudGrey), UiSharedService.TruncateToWidth(Loc.Get(typeKey), textWidth));
        drawList.AddText(text + new Vector2(0f, lineHeight + 2f * scale), ImGui.GetColorU32(ImGuiColors.DalamudGrey), UiSharedService.TruncateToWidth(summary, textWidth));
        return isClicked;
    }

    private static (FontAwesomeIcon Icon, string TypeKey) KindOf(NpcAction action) => action switch
    {
        NpcEmoteAction => (FontAwesomeIcon.Smile, "HousingNpc.Editor.ActEmote"),
        NpcMovementAction => (FontAwesomeIcon.Walking, "HousingNpc.Editor.ActMove"),
        NpcPathAction => (FontAwesomeIcon.Route, "HousingNpc.Editor.ActPath"),
        NpcRotationAction => (FontAwesomeIcon.SyncAlt, "HousingNpc.Editor.ActRotation"),
        NpcWaitAction => (FontAwesomeIcon.HourglassHalf, "HousingNpc.Editor.ActWait"),
        NpcIdleAction => (FontAwesomeIcon.MugHot, "HousingNpc.Editor.ActIdle"),
        NpcVisibilityAction => (FontAwesomeIcon.Eye, "HousingNpc.Editor.ActVisibility"),
        NpcTimelineAction => (FontAwesomeIcon.Film, "HousingNpc.Editor.ActTimeline"),
        NpcSyncAction => (FontAwesomeIcon.Handshake, "HousingNpc.Editor.ActSync"),
        _ => (FontAwesomeIcon.Question, "HousingNpc.Editor.ActUnknown"),
    };

    private string DescribeAction(NpcAction action) => action switch
    {
        NpcEmoteAction { StayInPose: true } emote => Loc.Get("HousingNpc.Editor.Summary.Held", EmoteName(emote.Emote)),
        NpcEmoteAction { Loop: true } emote => Loc.Get("HousingNpc.Editor.Summary.Repeated", EmoteName(emote.Emote)),
        NpcEmoteAction emote => EmoteName(emote.Emote),
        NpcMovementAction movement => SpeedName(movement.Speed),
        NpcPathAction path => Loc.Get("HousingNpc.Editor.Summary.Points", path.Points.Count),
        NpcRotationAction rotation => (StageNpcTransform.WrapAngle(rotation.TargetRotation) * (180f / MathF.PI)).ToString("0", Loc.CurrentCulture) + "°",
        NpcWaitAction wait => wait.Duration.ToString("0.#", Loc.CurrentCulture) + " s",
        NpcIdleAction => Loc.Get("HousingNpc.Editor.Summary.Idle"),
        NpcVisibilityAction visibility => Loc.Get(visibility.Visible ? "HousingNpc.Editor.Visible" : "HousingNpc.Editor.Summary.Hidden"),
        NpcTimelineAction timeline => Loc.Get("HousingNpc.Editor.Summary.Animations", timeline.TimelineIds.Count),
        NpcSyncAction => Loc.Get("HousingNpc.Editor.Summary.Sync"),
        _ => string.Empty,
    };

    private bool DrawActionParams(SceneEdit edit, HousingNpcEntry entry, int index, NpcAction action)
    {
        bool isChanged = false;
        switch (action)
        {
            case NpcEmoteAction emote:
                BeginRow(Loc.Get("HousingNpc.Editor.Emote"), ChoiceWidth * ImGuiHelpers.GlobalScale);
                ushort current = emote.Emote;
                ushort picked = DrawEmoteCombo("##emote", current);
                if (picked != current)
                {
                    emote.Emote = picked;
                    isChanged = true;
                }
                isChanged |= DrawSwitchRow(Loc.Get("HousingNpc.Editor.Loop"), emote.Loop, Loc.Get("HousingNpc.Editor.LoopTip"), on => emote.Loop = on);
                isChanged |= DrawSwitchRow(Loc.Get("HousingNpc.Editor.StayPose"), emote.StayInPose, Loc.Get("HousingNpc.Editor.StayPoseTip"), on => emote.StayInPose = on);
                isChanged |= DrawSecondsRow(Loc.Get("HousingNpc.Editor.Duration"), emote.Duration, Loc.Get("HousingNpc.Editor.EmoteSecTip"), seconds => emote.Duration = seconds);
                break;
            case NpcMovementAction movement:
                using (ImRaii.Disabled(edit.PlacementBlocked != null))
                {
                    isChanged |= DrawPositionRow(Loc.Get("HousingNpc.Editor.Target"), Loc.Get("HousingNpc.Editor.TargetTip"), new Vector3(movement.X, movement.Y, movement.Z),
                        p => (movement.X, movement.Y, movement.Z) = (p.X, p.Y, p.Z));
                }
                DrawButtonRow(null, Loc.Get("HousingNpc.Editor.UseMyPosition"), FontAwesomeIcon.Crosshairs, edit.PlacementBlocked, Loc.Get("HousingNpc.Editor.UseMyPositionTip"),
                    () => _ = RunInBackgroundAsync(() => _service.SetMovementToPlayerAsync(edit.Scene.Id, entry.Id, index)));
                isChanged |= DrawSpeedRow(Loc.Get("HousingNpc.Editor.Speed"), movement.Speed, movement.CustomSpeed, speed => movement.Speed = speed, custom => movement.CustomSpeed = custom);
                break;
            case NpcPathAction path:
                isChanged |= DrawPathPoints(path);
                DrawButtonRow(null, Loc.Get("HousingNpc.Editor.AddWaypoint"), FontAwesomeIcon.MapMarkerAlt, edit.PlacementBlocked, Loc.Get("HousingNpc.Editor.AddWaypointTip"),
                    () => _ = RunInBackgroundAsync(() => _service.AddPathPointAtPlayerAsync(edit.Scene.Id, entry.Id, index, false)));
                break;
            case NpcRotationAction rotation:
                isChanged |= DrawAngleRow(rotation.TargetRotation, angle => rotation.TargetRotation = angle);
                DrawButtonRow(null, Loc.Get("HousingNpc.Editor.UseMyFacing"), FontAwesomeIcon.LocationArrow, edit.PlacementBlocked, Loc.Get("HousingNpc.Editor.UseMyFacingTip"),
                    () => _ = RunInBackgroundAsync(() => _service.SetActionRotationToPlayerAsync(edit.Scene.Id, entry.Id, index)));
                break;
            case NpcWaitAction wait:
                isChanged |= DrawSecondsRow(Loc.Get("HousingNpc.Editor.Duration"), wait.Duration, null, seconds => wait.Duration = seconds);
                break;
            case NpcVisibilityAction visibility:
                isChanged |= DrawSwitchRow(Loc.Get("HousingNpc.Editor.Visible"), visibility.Visible, Loc.Get("HousingNpc.Editor.VisibleTip"), on => visibility.Visible = on);
                break;
            case NpcTimelineAction timeline:
                isChanged |= DrawTimelineIds(timeline);
                isChanged |= DrawSecondsRow(Loc.Get("HousingNpc.Editor.Duration"), timeline.Duration, null, seconds => timeline.Duration = seconds);
                break;
            case NpcSyncAction:
                DrawActionHelp("HousingNpc.Editor.SyncHelp");
                break;
            case NpcIdleAction:
                DrawActionHelp("HousingNpc.Editor.IdleHelp");
                break;
        }
        return isChanged;
    }

    private static void DrawActionHelp(string key)
    {
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + UiSharedService.PlainCardRowWidth());
        UiSharedService.ColorText(Loc.Get(key), ImGuiColors.DalamudGrey);
        ImGui.PopTextWrapPos();
    }

    private bool DrawPathPoints(NpcPathAction path)
    {
        bool isChanged = false;
        int removed = -1;
        var points = path.Points;
        float removeWidth = _uiShared.GetIconButtonSize(FontAwesomeIcon.Trash).X;
        for (int i = 0; i < points.Count; i++)
        {
            using var id = ImRaii.PushId("point" + i);
            var point = points[i];
            int index = i;
            isChanged |= DrawSpeedRow(Loc.Get("HousingNpc.Editor.Point", i + 1), point.Speed, point.CustomSpeed, speed => point.Speed = speed, custom => point.CustomSpeed = custom, removeWidth, () =>
            {
                using var color = ImRaii.PushColor(ImGuiCol.Text, UiSharedService.ThemeDestructive);
                if (_uiShared.IconButton(FontAwesomeIcon.Trash)) removed = index;
            });
        }
        if (removed >= 0) path.Points = [.. points.Where((_, i) => i != removed)];
        return isChanged || removed >= 0;
    }

    private static bool DrawSpeedRow(string label, NpcMoveSpeed speed, float custom, Action<NpcMoveSpeed> setSpeed, Action<float> setCustom, float trailingWidth = 0f, Action? drawTrailing = null)
    {
        bool isChanged = false;
        float comboWidth = 120f * ImGuiHelpers.GlobalScale;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        BeginRow(label, comboWidth + (drawTrailing == null ? 0f : trailingWidth + spacing));
        ImGui.SetNextItemWidth(comboWidth);
        using (var combo = UiSharedService.Combo("##speed", SpeedName(speed)))
        {
            if (combo)
            {
                foreach (var option in Enum.GetValues<NpcMoveSpeed>())
                {
                    if (!ImGui.Selectable(SpeedName(option), option == speed) || option == speed) continue;
                    setSpeed(option);
                    isChanged = true;
                }
            }
        }
        if (drawTrailing != null)
        {
            ImGui.SameLine();
            drawTrailing();
        }
        if (speed == NpcMoveSpeed.Custom)
            isChanged |= DrawNumberRow(Loc.Get("HousingNpc.Editor.CustomSpeed"), custom, "%.1f", Loc.Get("HousingNpc.Editor.CustomSpeedTip"), setCustom);
        return isChanged;
    }

    private static string SpeedName(NpcMoveSpeed speed) => speed switch
    {
        NpcMoveSpeed.Run => Loc.Get("HousingNpc.Editor.SpeedRun"),
        NpcMoveSpeed.Custom => Loc.Get("HousingNpc.Editor.SpeedCustom"),
        _ => Loc.Get("HousingNpc.Editor.SpeedWalk"),
    };

    private bool DrawTimelineIds(NpcTimelineAction timeline)
    {
        bool isChanged = false;
        string ids = string.Join(", ", timeline.TimelineIds);
        BeginRow(Loc.Get("HousingNpc.Editor.Animations"), ChoiceWidth * ImGuiHelpers.GlobalScale, Loc.Get("HousingNpc.Editor.TimelineIdsTip"));
        if (ImGui.InputTextWithHint("##timelineIds", Loc.Get("HousingNpc.Editor.TimelineIdsHint"), ref ids, 512))
        {
            timeline.TimelineIds = [.. ids.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(x => ushort.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out ushort id) ? id : (ushort)0)
                .Where(id => id != 0)];
            isChanged = true;
        }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.TimelineIdsTip"));

        BeginRow(string.Empty, ChoiceWidth * ImGuiHelpers.GlobalScale);
        ushort added = DrawTimelinePicker();
        if (added == 0) return isChanged;
        timeline.TimelineIds = [.. timeline.TimelineIds, added];
        return true;
    }

    private List<MenuItem> ActionChoices(SceneEdit edit, HousingNpcEntry entry)
    {
        return
        [
            Choice(() => new NpcEmoteAction()),
            Choice(() => new NpcMovementAction()) with
            {
                Run = () =>
                {
                    _openAction = entry.Actions.Count;
                    _ = RunInBackgroundAsync(() => _service.AddMovementAtPlayerAsync(edit.Scene.Id, entry.Id, false));
                },
                Blocked = edit.PlacementBlocked,
                Tooltip = Loc.Get("HousingNpc.Editor.ActMoveTip"),
            },
            Choice(() => new NpcPathAction()),
            Choice(() => new NpcRotationAction { TargetRotation = entry.Rotation }),
            Choice(() => new NpcWaitAction { Duration = 1f }),
            Choice(() => new NpcIdleAction()),
            Choice(() => new NpcVisibilityAction()),
            Choice(() => new NpcTimelineAction()),
            Choice(() => new NpcSyncAction()),
        ];

        MenuItem Choice(Func<NpcAction> create)
        {
            var (icon, typeKey) = KindOf(create());
            return new MenuItem(icon, Loc.Get(typeKey), () =>
            {
                _openAction = entry.Actions.Count;
                entry.Actions = [.. entry.Actions, create()];
                MarkChanged(edit, entry);
            });
        }
    }

    private List<(ushort Id, string Name, uint Icon)> Emotes()
    {
        if (_emotes != null) return _emotes;
        var list = new List<(ushort Id, string Name, uint Icon)> { ((ushort)0, Loc.Get("HousingNpc.Editor.EmoteNone"), 0u) };
        try
        {
            foreach (var e in _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>())
            {
                var name = e.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(name) || name.All(c => c is '-' or ' ')) continue;
                if (e.RowId == 0 || e.RowId > ushort.MaxValue) continue;
                list.Add(((ushort)e.RowId, name, e.Icon));
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Chargement de la feuille Emote échoué"); }

        DisambiguateEmoteNames(list);
        _emotes = list;
        return _emotes;
    }

    private void DisambiguateEmoteNames(List<(ushort Id, string Name, uint Icon)> list)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, name, _) in list)
            seen[name] = seen.GetValueOrDefault(name) + 1;

        for (int i = 0; i < list.Count; i++)
        {
            var (id, name, icon) = list[i];
            if (id == 0 || seen.GetValueOrDefault(name) <= 1) continue;
            list[i] = (id, $"{name} ({EmoteCommandOrId(id)})", icon);
        }
    }

    private string EmoteCommandOrId(ushort emoteId)
    {
        try
        {
            var command = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>()
                .GetRowOrDefault(emoteId)?.TextCommand.ValueNullable?.Command.ExtractText();
            if (!string.IsNullOrWhiteSpace(command)) return command;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Commande de texte introuvable pour l'émote {Emote}", emoteId);
        }
        return emoteId.ToString(CultureInfo.InvariantCulture);
    }

    private string EmoteName(ushort id)
    {
        if (id == 0) return Loc.Get("HousingNpc.Editor.EmoteNone");
        _emoteNames ??= Emotes().ToDictionary(e => e.Id, e => e.Name);
        return _emoteNames.TryGetValue(id, out string? name) ? name : $"Emote {id}";
    }

    private ushort DrawEmoteCombo(string id, ushort current, string? tooltip = null)
    {
        ushort result = current;
        using var combo = UiSharedService.Combo(id, EmoteName(current));
        if (!combo)
        {
            if (tooltip != null) UiSharedService.AttachToolTip(tooltip);
            return result;
        }

        DrawPickerFilter(ref _emoteFilter);
        float iconSize = ImGui.GetTextLineHeight();
        foreach (var (emoteId, name, icon) in Emotes())
        {
            if (_emoteFilter.Length > 0 && !name.Contains(_emoteFilter, StringComparison.OrdinalIgnoreCase)) continue;
            DrawEmoteIcon(icon, iconSize);
            ImGui.SameLine();
            if (ImGui.Selectable(name + "##" + emoteId.ToString(CultureInfo.InvariantCulture), emoteId == current)) result = emoteId;
        }
        return result;
    }

    private static void DrawPickerFilter(ref string filter)
    {
        if (ImGui.IsWindowAppearing())
        {
            filter = string.Empty;
            ImGui.SetKeyboardFocusHere();
        }
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##filter", Loc.Get("HousingNpc.Editor.Search"), ref filter, 50);
    }

    private void DrawEmoteIcon(uint iconId, float size)
    {
        if (iconId != 0 && !_badIcons.Contains(iconId))
        {
            try
            {
                var wrap = _textureProvider.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrDefault();
                if (wrap != null) { ImGui.Image(wrap.Handle, new Vector2(size)); return; }
            }
            catch
            {
                _badIcons.Add(iconId);
            }
        }
        ImGui.Dummy(new Vector2(size));
    }

    private List<(ushort Id, string Key)> Timelines()
    {
        if (_timelines != null) return _timelines;
        var list = new List<(ushort, string)>();
        try
        {
            foreach (var t in _dataManager.GetExcelSheet<Lumina.Excel.Sheets.ActionTimeline>())
            {
                if (t.RowId == 0 || t.RowId > ushort.MaxValue) continue;
                var key = t.Key.ExtractText();
                if (string.IsNullOrWhiteSpace(key)) continue;
                list.Add(((ushort)t.RowId, key));
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Chargement de la feuille ActionTimeline échoué"); }
        _timelines = list;
        return _timelines;
    }

    private ushort DrawTimelinePicker()
    {
        using var combo = UiSharedService.Combo("##timelinePicker", Loc.Get("HousingNpc.Editor.TimelineFind"));
        if (!combo) return 0;

        DrawPickerFilter(ref _timelineFilter);
        if (string.IsNullOrWhiteSpace(_timelineFilter))
        {
            UiSharedService.ColorTextWrapped(Loc.Get("HousingNpc.Editor.TimelineFindHint"), ImGuiColors.DalamudGrey);
            return 0;
        }

        ushort result = 0;
        int shown = 0;
        foreach (var (timelineId, key) in Timelines())
        {
            if (!key.Contains(_timelineFilter, StringComparison.OrdinalIgnoreCase)) continue;
            if (++shown > MaxTimelineResults)
            {
                ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.TimelineTooMany"));
                break;
            }
            if (ImGui.Selectable($"{key}  ({timelineId})##timeline{timelineId}")) result = timelineId;
        }
        return result;
    }
}
