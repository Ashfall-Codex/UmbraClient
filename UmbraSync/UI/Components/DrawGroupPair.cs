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
using UmbraSync.API.Dto.User;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Modules.Discovery.Services;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.UI.Handlers;

using UmbraSync.Modules;
namespace UmbraSync.UI.Components;

public class DrawGroupPair : DrawPairBase
{
    private GroupPairFullInfoDto _fullInfoDto;
    private GroupFullInfoDto _group;
    private readonly AutoDetectRequestService? _autoDetectRequestService;
    private readonly UmbraConfigService _mareConfig;
    private readonly ILogger _logger;
    public void UpdateData(GroupFullInfoDto group, GroupPairFullInfoDto fullInfoDto)
    {
        _group = group;
        _fullInfoDto = fullInfoDto;
    }

    public DrawGroupPair(string id, Pair entry, ApiController apiController,
        MareMediator mareMediator, GroupFullInfoDto group, GroupPairFullInfoDto fullInfoDto,
        UidDisplayHandler handler, UiSharedService uiSharedService, CharaDataManager charaDataManager,
        AutoDetectRequestService? autoDetectRequestService, ServerConfigurationManager serverConfigurationManager,
        UmbraConfigService mareConfig, ILogger logger)
        : base(id, entry, apiController, handler, uiSharedService, mareMediator, charaDataManager, serverConfigurationManager)
    {
        _group = group;
        _fullInfoDto = fullInfoDto;
        _autoDetectRequestService = autoDetectRequestService;
        _mareConfig = mareConfig;
        _logger = logger;
    }

    private bool IsOwner => string.Equals(_pair.UserData.UID, _group.OwnerUID, StringComparison.Ordinal);

    public bool ModerationOnly { get; init; }

    private bool UserIsOwner => string.Equals(_group.OwnerUID, _apiController.UID, StringComparison.OrdinalIgnoreCase);
    private bool EntryIsModerator => _fullInfoDto.GroupPairStatusInfo.IsModerator();
    private bool CanModerate => (UserIsOwner || _group.GroupUserInfo.IsModerator()) && !EntryIsModerator && !IsOwner;

    protected override bool CanPause => !ModerationOnly;
    protected override bool ShowProfileTint => !ModerationOnly;
    protected override bool HasMenu => !ModerationOnly || CanModerate || UserIsOwner;

    protected override bool CanInvite => _pair.UserPair == null && _pair.IsOnline && _autoDetectRequestService != null;

    protected override string InviteTooltip
        => string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.InviteTooltip"), _fullInfoDto.UserAliasOrUID);

    protected override void SendInvite()
    {
        if (!string.IsNullOrEmpty(_pair.UserData.UID))
            _ = SendGroupPairInviteAsync(_pair.UserData.UID, _fullInfoDto.UserAliasOrUID);
    }

    protected override void AddBadges(List<RowBadge> badges)
    {
        var quiet = UiSharedService.ThemeTextAccent;
        if (IsOwner)
            badges.Add(new RowBadge(FontAwesomeIcon.Crown, quiet, () => Loc.Get("GroupPair.Owner")));
        else if (_fullInfoDto.GroupPairStatusInfo.IsModerator())
            badges.Add(new RowBadge(FontAwesomeIcon.UserShield, quiet, () => Loc.Get("GroupPair.Moderator")));
        else if (_fullInfoDto.GroupPairStatusInfo.IsPinned())
            badges.Add(new RowBadge(FontAwesomeIcon.Thumbtack, quiet, () => Loc.Get("GroupPair.Pinned")));

        if (_pair.UserPair != null)
            badges.Add(new RowBadge(FontAwesomeIcon.UserCheck, quiet, () => Loc.Get("GroupPair.IndividuallyPaired.Short")));

        if (_pair.IsEffectivelyPaused && !_pair.IsPaused)
        {
            badges.Add(new RowBadge(FontAwesomeIcon.PauseCircle, ImGuiColors.DalamudYellow,
                () => string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.Paused"), _pair.UserData.AliasOrUID)));
        }

        var local = _mareConfig.Current.PairSyncOverrides.TryGetValue(_pair.UserData.UID, out var found) ? found : null;
        var own = _pair.UserPair?.OwnPermissions;
        var other = _pair.UserPair?.OtherPermissions;
        bool sounds = (local?.DisableSounds ?? false) || (own?.IsDisableSounds() ?? false) || (other?.IsDisableSounds() ?? false);
        bool animations = (local?.DisableAnimations ?? false) || (own?.IsDisableAnimations() ?? false) || (other?.IsDisableAnimations() ?? false);
        bool vfx = (local?.DisableVfx ?? false) || (own?.IsDisableVFX() ?? false) || (other?.IsDisableVFX() ?? false);
        var shell = _fullInfoDto.GroupUserPermissions;

        if (sounds || animations || vfx)
        {
            badges.Add(new RowBadge(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudYellow,
                () => LimitsTooltip("GroupPair.Permissions.Header", (_pair.UserPair == null, "GroupPair.Permissions.SyncshellOnly"), (sounds, "GroupPair.Permissions.SoundLabel"),
                    (animations, "GroupPair.Permissions.AnimLabel"), (vfx, "GroupPair.Permissions.VfxLabel"))));
        }
        else if (shell.IsDisableSounds() || shell.IsDisableAnimations() || shell.IsDisableVFX())
        {
            badges.Add(new RowBadge(FontAwesomeIcon.InfoCircle, quiet,
                () => LimitsTooltip("GroupPair.SyncshellPermissions.Header", (shell.IsDisableSounds(), "GroupPair.SyncshellPermissions.SoundDisabled"),
                    (shell.IsDisableAnimations(), "GroupPair.SyncshellPermissions.AnimDisabled"), (shell.IsDisableVFX(), "GroupPair.SyncshellPermissions.VfxDisabled"))));
        }
    }

    private static string LimitsTooltip(string header, params (bool Active, string Key)[] limits)
        => string.Join(Environment.NewLine, limits.Where(limit => limit.Active).Select(limit => "• " + Loc.Get(limit.Key)).Prepend(Loc.Get(header)));

    protected override void DrawMenu()
    {
        if (!ModerationOnly)
            DrawMemberMenu(_mareConfig.Current.PairSyncOverrides.TryGetValue(_pair.UserData.UID, out var found) ? found : null);
        if (!CanModerate && !UserIsOwner) return;

        if (!ModerationOnly) PopupMenu.Section(Loc.Get("GroupPair.Menu.ModerationHeader"));
        DrawModerationMenu(UserIsOwner, CanModerate, EntryIsModerator, _fullInfoDto.GroupPairStatusInfo.IsPinned());
    }

    // Même présentation que le menu des paires individuelles : actions, synchronisation, puis
    // la modération en bas, les actions destructrices en rouge.
    private void DrawMemberMenu(SyncOverrideEntry? localOverride)
    {
        if (_pair.IsVisible && PopupMenu.Row(FontAwesomeIcon.Eye, Loc.Get("DrawUserPair.Menu.Target"), "target"))
        {
            _mediator.Publish(new TargetPairMessage(_pair));
            ImGui.CloseCurrentPopup();
        }
        if (!_pair.IsEffectivelyPaused && PopupMenu.Row(FontAwesomeIcon.User, Loc.Get("DrawUserPair.Menu.Profile"), "profile"))
        {
            _displayHandler.OpenProfile(_pair);
            ImGui.CloseCurrentPopup();
        }
        if (CanInvite && PopupMenu.Row(FontAwesomeIcon.UserPlus, Loc.Get("GroupPair.Menu.Invite"), "invite"))
        {
            SendInvite();
            ImGui.CloseCurrentPopup();
        }
        DrawPauseMenuRow();
        if (_pair.IsVisible)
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
                _pair.ApplyLastReceivedData(forced: true);
                ImGui.CloseCurrentPopup();
            }
            UiSharedService.AttachToolTip(Loc.Get("DrawUserPair.Menu.ReloadTooltip"));
        }

        PopupMenu.Section(Loc.Get("DrawUserPair.Menu.SyncHeader"));
        var uid = _pair.UserData.UID;

        var isDisableSounds = localOverride?.DisableSounds ?? (_pair.UserPair?.OwnPermissions.IsDisableSounds() ?? false);
        if (PopupMenu.ToggleRow(FontAwesomeIcon.VolumeUp, Loc.Get("Syncshell.Cards.Perm.Sound"), !isDisableSounds, "sounds"))
        {
            var newState = !isDisableSounds;
            _mediator.Publish(new PairSyncOverrideChanged(uid, newState, null, null));
            if (_pair.UserPair != null)
            {
                var permissions = _pair.UserPair.OwnPermissions;
                permissions.SetDisableSounds(newState);
                _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
            }
            _pair.ApplyLastReceivedData(forced: true);
        }

        var isDisableAnims = localOverride?.DisableAnimations ?? (_pair.UserPair?.OwnPermissions.IsDisableAnimations() ?? false);
        if (PopupMenu.ToggleRow(FontAwesomeIcon.Running, Loc.Get("Syncshell.Cards.Perm.Anim"), !isDisableAnims, "anims"))
        {
            var newState = !isDisableAnims;
            _mediator.Publish(new PairSyncOverrideChanged(uid, null, newState, null));
            if (_pair.UserPair != null)
            {
                var permissions = _pair.UserPair.OwnPermissions;
                permissions.SetDisableAnimations(newState);
                _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
            }
            _pair.ApplyLastReceivedData(forced: true);
        }

        var isDisableVFX = localOverride?.DisableVfx ?? (_pair.UserPair?.OwnPermissions.IsDisableVFX() ?? false);
        if (PopupMenu.ToggleRow(FontAwesomeIcon.Sun, Loc.Get("Syncshell.Cards.Perm.Vfx"), !isDisableVFX, "vfx"))
        {
            var newState = !isDisableVFX;
            _mediator.Publish(new PairSyncOverrideChanged(uid, null, null, newState));
            if (_pair.UserPair != null)
            {
                var permissions = _pair.UserPair.OwnPermissions;
                permissions.SetDisableVFX(newState);
                _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
            }
            _pair.ApplyLastReceivedData(forced: true);
        }

        var isDisableHousing = localOverride?.DisableHousingMods ?? (_pair.UserPair?.OwnPermissions.IsDisableHousing() ?? false);
        if (PopupMenu.ToggleRow(FontAwesomeIcon.Home, Loc.Get("Syncshell.Cards.Perm.Housing"), !isDisableHousing, "housing"))
        {
            var newState = !isDisableHousing;
            _mediator.Publish(new PairSyncOverrideChanged(uid, null, null, null, newState));
            if (_pair.UserPair != null)
            {
                var permissions = _pair.UserPair.OwnPermissions;
                permissions.SetDisableHousing(newState);
                _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(_pair.UserData, permissions));
            }
        }

        if (_uiSharedService.Modules.IsEnabled(ModuleId.ChatPlus))
            UiSharedService.DrawTargetSoundOverrideCombo(_mareConfig, uid, "##pair_sound_");
    }

    private void DrawModerationMenu(bool userIsOwner, bool canModerate, bool entryIsMod, bool entryIsPinned)
    {
        var entryName = _pair.UserData.AliasOrUID;
        var danger = ImGuiColors.DalamudRed;

        if (canModerate)
        {
            if (PopupMenu.Row(FontAwesomeIcon.Thumbtack, Loc.Get(entryIsPinned ? "GroupPair.Menu.Unpin" : "GroupPair.Menu.Pin"), "pin"))
            {
                ImGui.CloseCurrentPopup();
                var userInfo = _fullInfoDto.GroupPairStatusInfo ^ GroupUserInfo.IsPinned;
                _ = RunModerationAsync(() => _apiController.GroupSetUserInfo(new GroupPairUserInfoDto(_fullInfoDto.Group, _fullInfoDto.User, userInfo)));
            }
            UiSharedService.AttachToolTip(Loc.Get("GroupPair.Menu.PinTooltip"));
        }

        if (userIsOwner)
        {
            if (PopupMenu.Row(FontAwesomeIcon.UserShield, Loc.Get(entryIsMod ? "GroupPair.Menu.Demote" : "GroupPair.Menu.Promote"), "mod")
                && UiSharedService.CtrlPressed())
            {
                ImGui.CloseCurrentPopup();
                var userInfo = _fullInfoDto.GroupPairStatusInfo ^ GroupUserInfo.IsModerator;
                _ = RunModerationAsync(() => _apiController.GroupSetUserInfo(new GroupPairUserInfoDto(_fullInfoDto.Group, _fullInfoDto.User, userInfo)));
            }
            UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.Menu.ModTooltip"), _fullInfoDto.UserAliasOrUID));
        }

        if (canModerate)
        {
            PopupMenu.Divider();
            if (PopupMenu.Row(FontAwesomeIcon.UserMinus, Loc.Get("GroupPair.Menu.Remove"), "remove", danger, danger) && UiSharedService.CtrlPressed())
            {
                ImGui.CloseCurrentPopup();
                _ = RunModerationAsync(() => _apiController.GroupRemoveUser(_fullInfoDto));
            }
            UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.Menu.RemoveTooltip"), entryName));

            if (PopupMenu.Row(FontAwesomeIcon.UserSlash, Loc.Get("GroupPair.Menu.Ban"), "ban", danger, danger)
                && (!ModerationOnly || UiSharedService.CtrlPressed()))
            {
                ImGui.CloseCurrentPopup();
                _mediator.Publish(new OpenBanUserPopupMessage(_pair, _group));
            }
            UiSharedService.AttachToolTip(ModerationOnly
                ? Loc.Get("GroupPair.Menu.BanTooltip") + UiSharedService.TooltipSeparator + Loc.Get("SyncshellAdmin.Cleanup.CtrlHint")
                : Loc.Get("GroupPair.Menu.BanTooltip"));
        }

        if (userIsOwner)
        {
            var warn = ImGuiColors.DalamudOrange;
            if (PopupMenu.Row(FontAwesomeIcon.Crown, Loc.Get("GroupPair.Menu.Transfer"), "transfer", warn, warn)
                && UiSharedService.CtrlPressed() && UiSharedService.ShiftPressed())
            {
                ImGui.CloseCurrentPopup();
                _ = RunModerationAsync(() => _apiController.GroupChangeOwnership(_fullInfoDto));
            }
            UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("GroupPair.Menu.TransferTooltip"), _fullInfoDto.UserAliasOrUID));
        }
    }

    private async Task RunModerationAsync(Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Échec d'une action de modération sur {gid}", _group.GID);
            _mediator.Publish(new NotificationMessage(Loc.Get("SyncshellAdmin.FailedTitle"), Loc.Get("SyncshellAdmin.Failed"), NotificationType.Error));
        }
    }

    private async Task SendGroupPairInviteAsync(string targetUid, string displayName)
    {
        if (_autoDetectRequestService == null) return;
        try
        {
            await _autoDetectRequestService.SendDirectUidRequestAsync(targetUid, displayName).ConfigureAwait(false);
        }
        catch
        {
            // errors are logged within the request service; ignore here
        }
    }
}