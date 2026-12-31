using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using System.Globalization;
using UmbraSync.API.Data.Extensions;
using UmbraSync.API.Dto.User;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.UI.Handlers;

using UmbraSync.Modules;
namespace UmbraSync.UI.Components;

public class DrawUserPair : DrawPairBase
{
    private readonly SelectGroupForPairUi _selectGroupForPairUi;
    private readonly UmbraConfigService _mareConfig;

    public DrawUserPair(string id, Pair entry, UidDisplayHandler displayHandler, ApiController apiController,
        MareMediator mareMediator, SelectGroupForPairUi selectGroupForPairUi,
        UiSharedService uiSharedService, CharaDataManager charaDataManager,
        ServerConfigurationManager serverConfigurationManager, UmbraConfigService mareConfig)
        : base(id, entry, apiController, displayHandler, uiSharedService, mareMediator, charaDataManager, serverConfigurationManager)
    {
        _selectGroupForPairUi = selectGroupForPairUi;
        _mareConfig = mareConfig;
    }

    protected override void AddBadges(List<RowBadge> badges)
    {
        if (_pair.UserPair is not { } userPair) return;

        var own = userPair.OwnPermissions;
        var other = userPair.OtherPermissions;
        var name = _pair.UserData.AliasOrUID;

        if (!(own.IsPaired() && other.IsPaired()))
        {
            badges.Add(new RowBadge(FontAwesomeIcon.ArrowUp, UiSharedService.AccentColor,
                () => string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.NotMutual"), name)));
        }
        else if (own.IsPaused() || other.IsPaused())
        {
            badges.Add(new RowBadge(FontAwesomeIcon.PauseCircle, ImGuiColors.DalamudYellow,
                () => string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.Paused"), name)));
        }

        if (own.IsDisableSounds() || other.IsDisableSounds() || own.IsDisableAnimations() || other.IsDisableAnimations()
            || own.IsDisableVFX() || other.IsDisableVFX() || own.IsDisableHousing() || other.IsDisableHousing())
        {
            badges.Add(new RowBadge(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudYellow, () => LimitsTooltip(name,
                ("DrawUserPair.Permissions.SoundDisabled", own.IsDisableSounds(), other.IsDisableSounds()),
                ("DrawUserPair.Permissions.AnimDisabled", own.IsDisableAnimations(), other.IsDisableAnimations()),
                ("DrawUserPair.Permissions.VfxDisabled", own.IsDisableVFX(), other.IsDisableVFX()),
                ("DrawUserPair.Permissions.HousingDisabled", own.IsDisableHousing(), other.IsDisableHousing()))));
        }
    }

    private static string LimitsTooltip(string name, params (string Key, bool Own, bool Other)[] limits)
    {
        var lines = new List<string> { Loc.Get("DrawUserPair.Permissions.Header") };
        foreach (var (key, own, other) in limits)
        {
            if (!own && !other) continue;
            lines.Add("• " + string.Format(CultureInfo.CurrentCulture, Loc.Get(key), name));
            lines.Add("   " + string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.Permissions.StatusLine"),
                Loc.Get(own ? "Common.Disabled" : "Common.Enabled"), Loc.Get(other ? "Common.Disabled" : "Common.Enabled")));
        }
        return string.Join(Environment.NewLine, lines);
    }

    protected override void DrawMenu() => DrawPairedClientMenu(_pair);

    private void DrawPairedClientMenu(Pair entry)
    {
        var entryUID = entry.UserData.AliasOrUID;

        if (entry.IsVisible && PopupMenu.Row(FontAwesomeIcon.Eye, Loc.Get("DrawUserPair.Menu.Target"), "target"))
        {
            _mediator.Publish(new TargetPairMessage(entry));
            ImGui.CloseCurrentPopup();
        }
        if (!entry.IsEffectivelyPaused)
        {
            if (PopupMenu.Row(FontAwesomeIcon.User, Loc.Get("DrawUserPair.Menu.Profile"), "profile"))
            {
                _displayHandler.OpenProfile(entry);
                ImGui.CloseCurrentPopup();
            }
            UiSharedService.AttachToolTip(Loc.Get("DrawUserPair.Menu.ProfileTooltip"));
        }
        if (entry.IsVisible)
        {
#if DEBUG
            if (PopupMenu.Row(FontAwesomeIcon.PersonCircleQuestion, Loc.Get("DrawUserPair.Menu.Analysis"), "analysis"))
            {
                _displayHandler.OpenAnalysis(_pair);
                ImGui.CloseCurrentPopup();
            }
#endif
            if (PopupMenu.Row(FontAwesomeIcon.Sync, Loc.Get("DrawUserPair.Menu.Reload"), "reload"))
            {
                entry.ApplyLastReceivedData(forced: true);
                ImGui.CloseCurrentPopup();
            }
            UiSharedService.AttachToolTip(Loc.Get("DrawUserPair.Menu.ReloadTooltip"));
        }

        DrawPauseMenuRow();
        if (PopupMenu.Row(FontAwesomeIcon.PlayCircle, Loc.Get("DrawUserPair.Menu.CyclePause"), "cyclepause"))
        {
            _mediator.Publish(new CyclePauseMessage(entry.UserData));
            ImGui.CloseCurrentPopup();
        }
        if (PopupMenu.Row(FontAwesomeIcon.Folder, Loc.Get("DrawUserPair.Menu.PairGroups"), "groups"))
        {
            _selectGroupForPairUi.Open(entry);
        }
        UiSharedService.AttachToolTip(AppendSeenInfo(string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.Menu.PairGroupsTooltip"), entryUID)));

        PopupMenu.Section(Loc.Get("DrawUserPair.Menu.SyncHeader"));
        var own = entry.OwnPermissions;

        var isDisableSounds = own.IsDisableSounds();
        if (PopupMenu.ToggleRow(FontAwesomeIcon.VolumeUp, Loc.Get("Syncshell.Cards.Perm.Sound"), !isDisableSounds, "sounds"))
        {
            var permissions = entry.OwnPermissions;
            permissions.SetDisableSounds(!isDisableSounds);
            _mediator.Publish(new PairSyncOverrideChanged(entry.UserData.UID, permissions.IsDisableSounds(), null, null));
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(entry.UserData, permissions));
        }

        var isDisableAnims = own.IsDisableAnimations();
        if (PopupMenu.ToggleRow(FontAwesomeIcon.Running, Loc.Get("Syncshell.Cards.Perm.Anim"), !isDisableAnims, "anims"))
        {
            var permissions = entry.OwnPermissions;
            permissions.SetDisableAnimations(!isDisableAnims);
            _mediator.Publish(new PairSyncOverrideChanged(entry.UserData.UID, null, permissions.IsDisableAnimations(), null));
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(entry.UserData, permissions));
        }

        var isDisableVFX = own.IsDisableVFX();
        if (PopupMenu.ToggleRow(FontAwesomeIcon.Sun, Loc.Get("Syncshell.Cards.Perm.Vfx"), !isDisableVFX, "vfx"))
        {
            var permissions = entry.OwnPermissions;
            permissions.SetDisableVFX(!isDisableVFX);
            _mediator.Publish(new PairSyncOverrideChanged(entry.UserData.UID, null, null, permissions.IsDisableVFX()));
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(entry.UserData, permissions));
        }

        if (_uiSharedService.Modules.IsEnabled(ModuleId.Housing))
        {
            var isDisableHousing = own.IsDisableHousing();
            if (PopupMenu.ToggleRow(FontAwesomeIcon.Home, Loc.Get("Syncshell.Cards.Perm.Housing"), !isDisableHousing, "housing"))
            {
                var permissions = entry.OwnPermissions;
                permissions.SetDisableHousing(!isDisableHousing);
                _mediator.Publish(new PairSyncOverrideChanged(entry.UserData.UID, null, null, null, permissions.IsDisableHousing()));
                _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(entry.UserData, permissions));
            }

            var scenarioOverride = _mareConfig.Current.PairSyncOverrides.TryGetValue(entry.UserData.UID, out var scenarioEntry)
                ? scenarioEntry.DisableHousingScenarios
                : null;
            var isDisableScenarios = scenarioOverride ?? _mareConfig.Current.DefaultDisableHousingScenarios;
            if (PopupMenu.ToggleRow(FontAwesomeIcon.UserFriends, Loc.Get("DrawUserPair.Menu.PermScenarios"), !isDisableScenarios, "scenarios"))
            {
                _mediator.Publish(new PairSyncOverrideChanged(entry.UserData.UID, null, null, null, null, !isDisableScenarios));
            }
            UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.Menu.HousingScenariosTooltip"), entryUID));

            var stagesOverride = _mareConfig.Current.PairSyncOverrides.TryGetValue(entry.UserData.UID, out var stagesEntry)
                ? stagesEntry.DisableStages
                : null;
            var isDisableStages = stagesOverride ?? _mareConfig.Current.DefaultDisableStages;
            var stagesBlocked = _uiSharedService.StagehandRequirement;
            using (ImRaii.Disabled(stagesBlocked != null))
            {
                if (PopupMenu.ToggleRow(FontAwesomeIcon.Cubes, Loc.Get("DrawUserPair.Menu.PermStages"), !isDisableStages, "stages") && stagesBlocked == null)
                {
                    _mediator.Publish(new PairSyncOverrideChanged(entry.UserData.UID, null, null, null, null, null, !isDisableStages));
                }
            }
            UiSharedService.AttachToolTip(stagesBlocked ?? string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.Menu.StagesTooltip"), entryUID));
        }
        if (_uiSharedService.Modules.IsEnabled(ModuleId.ChatPlus))
            UiSharedService.DrawTargetSoundOverrideCombo(_mareConfig, entry.UserData.UID, "##pair_sound_");
        PopupMenu.Divider();
        var danger = ImGuiColors.DalamudRed;
        if (PopupMenu.Row(FontAwesomeIcon.Trash, Loc.Get("DrawUserPair.Menu.Unpair"), "unpair", danger, danger) && UiSharedService.CtrlPressed())
        {
            _ = _apiController.UserRemovePair(new(entry.UserData));
        }
        UiSharedService.AttachToolTip(AppendSeenInfo(string.Format(CultureInfo.CurrentCulture, Loc.Get("DrawUserPair.Menu.UnpairTooltip"), entryUID)));
    }
}
