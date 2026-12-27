using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Enum;
using UmbraSync.API.Data.Extensions;
using UmbraSync.API.Dto;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.Establishment;
using UmbraSync.API.Dto.Group;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.API.Dto.User;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Notification;
using UmbraSync.Localization;

namespace UmbraSync.WebAPI.SignalR;

public partial class ApiController
{
    public Task Client_DownloadReady(Guid requestId)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Server sent {requestId} ready", requestId);
        Mediator.Publish(new DownloadReadyMessage(requestId));
        return Task.CompletedTask;
    }

    public Task Client_GroupChangePermissions(GroupPermissionDto groupPermission)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_GroupChangePermissions: {gid}", groupPermission.Group.GID);
        ExecuteSafely(() => _pairManager.SetGroupPermissions(groupPermission));
        return Task.CompletedTask;
    }

    public Task Client_GroupPairChangePermissions(GroupPairUserPermissionDto permissionDto)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_GroupPairChangePermissions: {gid} for {uid}", permissionDto.Group.GID, permissionDto.User.UID);
        ExecuteSafely(() =>
        {
            if (string.Equals(permissionDto.UID, UID, StringComparison.Ordinal))
                _pairManager.SetGroupUserPermissions(permissionDto);
            else
                _pairManager.SetGroupPairUserPermissions(permissionDto);
        });
        return Task.CompletedTask;
    }

    public Task Client_GroupDelete(GroupDto groupDto)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_GroupDelete: {gid}", groupDto.Group.GID);
        ExecuteSafely(() => _pairManager.RemoveGroup(groupDto.Group));
        return Task.CompletedTask;
    }

    public Task Client_GroupPairChangeUserInfo(GroupPairUserInfoDto userInfo)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_GroupPairChangeUserInfo: {gid} for {uid}", userInfo.Group.GID, userInfo.User.UID);
        ExecuteSafely(() =>
        {
            if (string.Equals(userInfo.UID, UID, StringComparison.Ordinal)) _pairManager.SetGroupStatusInfo(userInfo);
            else _pairManager.SetGroupPairStatusInfo(userInfo);
        });
        return Task.CompletedTask;
    }

    public Task Client_GroupPairJoined(GroupPairFullInfoDto groupPairInfoDto)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_GroupPairJoined: {gid} for {uid}", groupPairInfoDto.Group.GID, groupPairInfoDto.User.UID);
        ExecuteSafely(() => _pairManager.AddGroupPair(groupPairInfoDto));
        return Task.CompletedTask;
    }

    public Task Client_GroupPairLeft(GroupPairDto groupPairDto)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_GroupPairLeft: {gid} for {uid}", groupPairDto.Group.GID, groupPairDto.User.UID);
        ExecuteSafely(() => _pairManager.RemoveGroupPair(groupPairDto));
        if (string.Equals(groupPairDto.User.UID, _connectionDto?.User.UID, StringComparison.Ordinal))
        {
            Mediator.Publish(new GroupLeftMessage(groupPairDto.Group.GID));
        }
        return Task.CompletedTask;
    }

    public Task Client_GroupSendFullInfo(GroupFullInfoDto groupInfo)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_GroupSendFullInfo: {gid}", groupInfo.Group.GID);
        ExecuteSafely(() => _pairManager.AddGroup(groupInfo));
        return Task.CompletedTask;
    }

    public Task Client_GroupSendInfo(GroupInfoDto groupInfo)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_GroupSendInfo: {gid}", groupInfo.Group.GID);
        ExecuteSafely(() => _pairManager.SetGroupInfo(groupInfo));
        return Task.CompletedTask;
    }

    public Task Client_ReceiveServerMessage(MessageSeverity messageSeverity, string message)
    {
        if (ServerState is Utils.ServerState.Offline or Utils.ServerState.Disconnected or Utils.ServerState.Disconnecting)
            return Task.CompletedTask;

        switch (messageSeverity)
        {
            case MessageSeverity.Error:
                Mediator.Publish(new NotificationMessage(Loc.Get("Notification.Server.Warning") + " " + _serverManager.CurrentServer.ServerName, message, NotificationType.Error, TimeSpan.FromSeconds(7.5)));
                _notificationTracker.Upsert(NotificationEntry.ServerMessageError(_serverManager.CurrentServer.ServerName, message));
                break;

            case MessageSeverity.Warning:
                Mediator.Publish(new NotificationMessage(Loc.Get("Notification.Server.Warning") + " " + _serverManager.CurrentServer.ServerName, message, NotificationType.Warning, TimeSpan.FromSeconds(7.5)));
                _notificationTracker.Upsert(NotificationEntry.ServerMessageWarning(_serverManager.CurrentServer.ServerName, message));
                break;

            case MessageSeverity.Information:
                if (_doNotNotifyOnNextInfo)
                {
                    _doNotNotifyOnNextInfo = false;
                    break;
                }
                // Anciens serveurs : ces messages texte doublonnent Client_ReceivePairRequest / Client_PairRequestAccepted
                if (message.StartsWith("Nearby Request:", StringComparison.Ordinal)
                    || message.StartsWith("Nearby Accept:", StringComparison.Ordinal))
                    break;
                var enrichedMessage = message;
                if (_configService.Current.EnableAutoDetectDiscovery)
                {
                    enrichedMessage += "\n" + Loc.Get("Notification.NearbyDetection.Enabled");
                }
                Mediator.Publish(new NotificationMessage(Loc.Get("Notification.Server.Info") + " " + _serverManager.CurrentServer.ServerName, enrichedMessage, NotificationType.Success, TimeSpan.FromSeconds(5)));
                break;
        }

        return Task.CompletedTask;
    }

    public Task Client_ReceiveBroadcast(BroadcastMessageDto broadcast)
    {
        if (broadcast == null || string.IsNullOrWhiteSpace(broadcast.Message))
            return Task.CompletedTask;

        if (ServerState is Utils.ServerState.Offline or Utils.ServerState.Disconnected or Utils.ServerState.Disconnecting)
            return Task.CompletedTask;

        Logger.LogInformation("Client_ReceiveBroadcast: {severity}", broadcast.Severity);
        Mediator.Publish(new ServerBroadcastMessage(broadcast.Message.Trim(), broadcast.Severity));
        return Task.CompletedTask;
    }

    public Task Client_ForceDisconnect(string reason)
    {
        Logger.LogWarning("Client_ForceDisconnect reçu du serveur");

        var message = string.IsNullOrWhiteSpace(reason) ? Loc.Get("Notification.ForceDisconnect.Body") : reason;
        Mediator.Publish(new NotificationMessage(Loc.Get("Notification.ForceDisconnect.Title"), message,
            NotificationType.Error, TimeSpan.FromSeconds(15)));
        Mediator.Publish(new ServerBroadcastMessage(message, MessageSeverity.Error));

        _ = Task.Run(async () =>
        {
            try
            {
                await StopConnection(Utils.ServerState.Unauthorized).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Échec de la déconnexion demandée par le serveur");
            }
        });

        return Task.CompletedTask;
    }

    public Task Client_UpdateSystemInfo(SystemInfoDto systemInfo)
    {
        SystemInfoDto = systemInfo;
        return Task.CompletedTask;
    }

    /// <summary>
    /// No-op handler for the server-side keep-alive padding. The payload is intentionally
    /// discarded — its only purpose is to inject application-level traffic on the wire
    /// to defeat stateful middleboxes that drop the WS conntrack on short idle windows.
    /// </summary>
    public Task Client_KeepAlive(byte[] padding)
    {
        // discard payload — see XML doc above
        return Task.CompletedTask;
    }

    public Task Client_UserAddClientPair(UserPairDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UserAddClientPair: {uid}", dto.User.UID);
        ExecuteSafely(() => _pairManager.AddUserPair(dto));
        return Task.CompletedTask;
    }

    public Task Client_ReceivePairRequest(UserDto requester)
    {
        if (requester is null) return Task.CompletedTask;

        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_ReceivePairRequest: {uid}", requester.User.UID);

        ExecuteSafely(() =>
        {
            var uid = requester.User.UID;
            if (string.IsNullOrEmpty(uid)) return;
            var alias = requester.User.Alias ?? string.Empty;
            // Pas de nom d'affichage : seul l'alias ou l'UID du demandeur identifie la demande
            Mediator.Publish(new ManualPairInviteMessage(uid, alias, UID, null, $"pair-request-{uid}"));
        });

        return Task.CompletedTask;
    }

    public Task Client_PairRequestAccepted(UserDto acceptor)
    {
        if (acceptor?.User is null || string.IsNullOrEmpty(acceptor.User.UID)) return Task.CompletedTask;

        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_PairRequestAccepted: {uid}", acceptor.User.UID);

        ExecuteSafely(() => Mediator.Publish(new PairRequestAcceptedMessage(acceptor.User)));
        return Task.CompletedTask;
    }

    public Task Client_FilesReUploadRequested(List<string> hashes)
    {
        if (hashes is null || hashes.Count == 0) return Task.CompletedTask;

        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_FilesReUploadRequested: {count} hash(es)", hashes.Count);

        var copy = hashes.Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
        ExecuteSafely(() => Mediator.Publish(new FilesReUploadRequestedMessage(copy)));
        return Task.CompletedTask;
    }

    public Task Client_UserTypingState(TypingStateDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_UserTypingState: {uid} typing={typing}", dto.User.UID, dto.IsTyping);
        Mediator.Publish(new UserTypingStateMessage(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveCharacterData(OnlineUserCharaDataDto dataDto)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_UserReceiveCharacterData: {uid}", dataDto.User.UID);
        ExecuteSafely(() => _pairManager.ReceiveCharaData(dataDto));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveUploadStatus(UserDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Client_UserReceiveUploadStatus: {uid}", dto.User.UID);
        ExecuteSafely(() => _pairManager.ReceiveUploadStatus(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserRemoveClientPair(UserDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UserRemoveClientPair: {uid}", dto.User.UID);
        ExecuteSafely(() => _pairManager.RemoveUserPair(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserSendOffline(UserDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UserSendOffline: {uid}", dto.User.UID);
        ExecuteSafely(() =>
        {
            _pairManager.MarkPairOffline(dto.User);
            Mediator.Publish(new PairOfflineMessage(dto.User));
        });
        return Task.CompletedTask;
    }

    public Task Client_UserSendOnline(OnlineUserIdentDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UserSendOnline: {uid}", dto.User.UID);
        ExecuteSafely(() => _pairManager.MarkPairOnline(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateOtherPairPermissions(UserPermissionsDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UserUpdateOtherPairPermissions: {uid}", dto.User.UID);
        ExecuteSafely(() => _pairManager.UpdatePairPermissions(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateProfile(UserDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UserUpdateProfile: {uid}", dto.User.UID);
        ExecuteSafely(() =>
        {
            Mediator.Publish(new ClearProfileDataMessage(dto.User, null, null));
            if (dto.WorldId is > 0) Mediator.Publish(new RpProfileDeletedMessage(dto.User, dto.WorldId.Value));
        });
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UserUpdateSelfPairPermissions: {uid}", dto.User.UID);
        ExecuteSafely(() =>
        {
            if (_pauseCoordinator.ShouldIgnorePauseUpdate(dto.User.UID, dto.Permissions.IsPaused()))
            {
                var pair = _pairManager.GetPairByUID(dto.User.UID);
                if (pair?.CanSetIndividualPermissions == true)
                {
                    var corrected = dto.Permissions;
                    corrected.SetPaused(pair.OwnPermissions.IsPaused());
                    dto = dto with { Permissions = corrected };
                }
            }

            _pairManager.UpdateSelfPairPermissions(dto);
        });
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateDefaultPermissions(DefaultPermissionsDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UserUpdateDefaultPermissions");
        ExecuteSafely(() => Mediator.Publish(new DefaultPermissionsUpdatedMessage(dto)));
        return Task.CompletedTask;
    }

    public Task Client_UpdateUserIndividualPairStatusDto(UserIndividualPairStatusDto dto)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_UpdateUserIndividualPairStatusDto: {uid} = {status}", dto.User.UID, dto.IndividualPairStatus);
        ExecuteSafely(() => _pairManager.UpdateIndividualPairStatus(dto));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyJoin(UserData userData)
    {
        Logger.LogDebug("Client_GposeLobbyJoin: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GposeLobbyUserJoin(userData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyLeave(UserData userData)
    {
        Logger.LogDebug("Client_GposeLobbyLeave: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyUserLeave(userData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushCharacterData(CharaDataDownloadDto charaDownloadDto)
    {
        if (charaDownloadDto?.Uploader?.UID == null) return Task.CompletedTask;
        Logger.LogDebug("Client_GposeLobbyPushCharacterData: {dto}", charaDownloadDto.Uploader);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceiveCharaData(charaDownloadDto)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushPoseData(UserData userData, PoseData poseData)
    {
        Logger.LogDebug("Client_GposeLobbyPushPoseData: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceivePoseData(userData, poseData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushWorldData(UserData userData, WorldData worldData)
    {
        Logger.LogDebug("Client_GposeLobbyPushWorldData: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceiveWorldData(userData, worldData)));
        return Task.CompletedTask;
    }

    public Task Client_StageEditSessionUpdate(StageEditSessionDto session)
    {
        if (session == null) return Task.CompletedTask;
        Logger.LogDebug("Client_StageEditSessionUpdate: {share} révision {revision}", session.ShareId, session.ContentRevision);
        ExecuteSafely(() => Mediator.Publish(new StageEditSessionMessage(session)));
        return Task.CompletedTask;
    }

    public void OnStageEditSessionUpdate(Action<StageEditSessionDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_StageEditSessionUpdate), act);
    }

    public void OnDownloadReady(Action<Guid> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_DownloadReady), act);
    }

    public void OnGroupChangePermissions(Action<GroupPermissionDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupChangePermissions), act);
    }

    public void OnGroupPairChangePermissions(Action<GroupPairUserPermissionDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupPairChangePermissions), act);
    }

    public void OnGroupDelete(Action<GroupDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupDelete), act);
    }

    public void OnGroupPairChangeUserInfo(Action<GroupPairUserInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupPairChangeUserInfo), act);
    }

    public void OnGroupPairJoined(Action<GroupPairFullInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupPairJoined), act);
    }

    public void OnGroupPairLeft(Action<GroupPairDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupPairLeft), act);
    }

    public void OnGroupSendFullInfo(Action<GroupFullInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupSendFullInfo), act);
    }

    public void OnGroupSendInfo(Action<GroupInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupSendInfo), act);
    }

    public void OnReceiveServerMessage(Action<MessageSeverity, string> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_ReceiveServerMessage), act);
    }

    public void OnReceiveBroadcast(Action<BroadcastMessageDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_ReceiveBroadcast), act);
    }

    public void OnForceDisconnect(Action<string> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_ForceDisconnect), act);
    }

    public void OnUpdateSystemInfo(Action<SystemInfoDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UpdateSystemInfo), act);
    }

    public void OnKeepAlive(Action<byte[]> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_KeepAlive), act);
    }

    public void OnUserAddClientPair(Action<UserPairDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserAddClientPair), act);
    }

    public void OnReceivePairRequest(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_ReceivePairRequest), act);
    }

    public void OnPairRequestAccepted(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_PairRequestAccepted), act);
    }

    public void OnFilesReUploadRequested(Action<List<string>> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_FilesReUploadRequested), act);
    }

    public void OnUserTypingState(Action<TypingStateDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserTypingState), act);
    }

    public void OnUserReceiveCharacterData(Action<OnlineUserCharaDataDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserReceiveCharacterData), act);
    }

    public void OnUserReceiveUploadStatus(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserReceiveUploadStatus), act);
    }

    public void OnUserRemoveClientPair(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserRemoveClientPair), act);
    }

    public void OnUserSendOffline(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserSendOffline), act);
    }

    public void OnUserSendOnline(Action<OnlineUserIdentDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserSendOnline), act);
    }

    public void OnUserUpdateOtherPairPermissions(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdateOtherPairPermissions), act);
    }

    public void OnUserUpdateDefaultPermissions(Action<DefaultPermissionsDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdateDefaultPermissions), act);
    }

    public void OnUpdateUserIndividualPairStatusDto(Action<UserIndividualPairStatusDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UpdateUserIndividualPairStatusDto), act);
    }

    public void OnUserUpdateProfile(Action<UserDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdateProfile), act);
    }

    public void OnUserUpdateSelfPairPermissions(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_UserUpdateSelfPairPermissions), act);
    }

    public void OnGposeLobbyJoin(Action<UserData> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyJoin), act);
    }

    public void OnGposeLobbyLeave(Action<UserData> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyLeave), act);
    }

    public void OnGposeLobbyPushCharacterData(Action<CharaDataDownloadDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyPushCharacterData), act);
    }

    public void OnGposeLobbyPushPoseData(Action<UserData, PoseData> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyPushPoseData), act);
    }

    public void OnGposeLobbyPushWorldData(Action<UserData, WorldData> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GposeLobbyPushWorldData), act);
    }

    public Task Client_GroupSendProfile(GroupProfileDto profile)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Client_GroupSendProfile: {gid}", profile.Group?.GID);
        Mediator.Publish(new GroupProfileUpdatedMessage(profile));
        return Task.CompletedTask;
    }

    public void OnGroupSendProfile(Action<GroupProfileDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_GroupSendProfile), act);
    }


    public Task Client_McdfShareReceived(string ownerUid, string description)
    {
        Logger.LogInformation("Client_McdfShareReceived");
        Mediator.Publish(new McdfShareReceivedMessage(ownerUid, description));
        return Task.CompletedTask;
    }

    public void OnMcdfShareReceived(Action<string, string> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_McdfShareReceived), act);
    }

    public Task Client_EstablishmentAffiliationRequested(EstablishmentAffiliationDto dto)
    {
        if (dto == null) return Task.CompletedTask;
        Mediator.Publish(new EstablishmentAffiliationRequestedMessage(dto));
        return Task.CompletedTask;
    }

    public void OnEstablishmentAffiliationRequested(Action<EstablishmentAffiliationDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_EstablishmentAffiliationRequested), act);
    }

    public Task Client_EstablishmentAffiliationResponded(EstablishmentAffiliationDto dto)
    {
        if (dto == null) return Task.CompletedTask;
        Mediator.Publish(new EstablishmentAffiliationRespondedMessage(dto));
        return Task.CompletedTask;
    }

    public void OnEstablishmentAffiliationResponded(Action<EstablishmentAffiliationDto> act)
    {
        if (_initialized) return;
        _mareHub!.On(nameof(Client_EstablishmentAffiliationResponded), act);
    }

    private void ExecuteSafely(Action act)
    {
        if (_bootstrapInProgress)
        {
            lock (_bootstrapLock)
            {
                if (_bootstrapInProgress)
                {
                    _pendingBootstrapCallbacks.Enqueue(act);
                    return;
                }
            }
        }

        try
        {
            act();
        }
        catch (Exception ex)
        {
            Logger.LogCritical(ex, "Error on executing safely");
        }
    }

    private void BeginBootstrap()
    {
        lock (_bootstrapLock)
        {
            _bootstrapInProgress = true;
            // Drain any leftover callback from a previous (cancelled) bootstrap.
            while (_pendingBootstrapCallbacks.TryDequeue(out _)) { /* discard */ }
        }
    }

    private void AbortBootstrap()
    {
        lock (_bootstrapLock)
        {
            // Discard pending callbacks; we're aborting and they're no longer relevant.
            while (_pendingBootstrapCallbacks.TryDequeue(out _)) { /* discard */ }
            _bootstrapInProgress = false;
        }
    }

    private void DrainBootstrapCallbacks()
    {
        while (_pendingBootstrapCallbacks.TryDequeue(out var act))
        {
            try
            {
                act();
            }
            catch (Exception ex)
            {
                Logger.LogCritical(ex, "Error draining bootstrap callback");
            }
        }

        lock (_bootstrapLock)
        {
            while (_pendingBootstrapCallbacks.TryDequeue(out var act))
            {
                try
                {
                    act();
                }
                catch (Exception ex)
                {
                    Logger.LogCritical(ex, "Error draining bootstrap callback");
                }
            }
            _bootstrapInProgress = false;
        }
    }
}