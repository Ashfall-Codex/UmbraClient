using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Reflection;
using System.Globalization;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Extensions;
using UmbraSync.API.Dto;
using UmbraSync.API.Dto.User;
using UmbraSync.API.SignalR;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Notification;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.Localization;
using UmbraSync.WebAPI.SignalR.Utils;

using UmbraSync.Modules;
namespace UmbraSync.WebAPI.SignalR;

#pragma warning disable MA0040
public sealed partial class ApiController : DisposableMediatorSubscriberBase, IMareHubClient
{
    public const string UmbraServer = "UmbraSync";
    public const string UmbraServiceUri = "wss://umbra-sync.net/";
    public const string UmbraDevServer = "UmbraSync Dev";
    public const string UmbraDevServiceUri = "ws://srv02-atrama/";
    public const string UmbraServiceApiUri = "wss://umbra-sync.net/";
    public const string UmbraServiceHubUri = "wss://umbra-sync.net/mare";

    private readonly DalamudUtilService _dalamudUtil;
    private readonly HubFactory _hubFactory;
    private readonly UmbraConfigService _configService;
    private readonly PairManager _pairManager;
    private readonly ServerConfigurationManager _serverManager;
    private readonly TokenProvider _tokenProvider;
    private readonly NotificationTracker _notificationTracker;
    private readonly PauseCoordinator _pauseCoordinator;
    private CancellationTokenSource _connectionCancellationTokenSource;
    private readonly IModuleRegistry _modules;
    private ConnectionDto? _connectionDto;
    private string _connectedServerUri = string.Empty;
    private Version? _announcedClientVersion;
    private bool _doNotNotifyOnNextInfo;
    private CancellationTokenSource? _healthCheckTokenSource = new();
    private bool _initialized;
    private HubConnection? _mareHub;
    private ServerState _serverState;
    private readonly Lock _bootstrapLock = new();
    private volatile bool _bootstrapInProgress;
    private readonly ConcurrentQueue<Action> _pendingBootstrapCallbacks = new();

    public ApiController(ILogger<ApiController> logger, HubFactory hubFactory, DalamudUtilService dalamudUtil,
        PairManager pairManager, ServerConfigurationManager serverManager, MareMediator mediator,
        TokenProvider tokenProvider, NotificationTracker notificationTracker, UmbraConfigService configService,
        PauseCoordinator pauseCoordinator, IModuleRegistry moduleRegistry) : base(logger, mediator)
    {
        _modules = moduleRegistry;
        _hubFactory = hubFactory;
        _dalamudUtil = dalamudUtil;
        _pairManager = pairManager;
        _serverManager = serverManager;
        _tokenProvider = tokenProvider;
        _notificationTracker = notificationTracker;
        _configService = configService;
        _pauseCoordinator = pauseCoordinator;
        _connectionCancellationTokenSource = new CancellationTokenSource();

        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => DalamudUtilOnLogIn());
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => DalamudUtilOnLogOut());
        Mediator.Subscribe<HubClosedMessage>(this, (msg) => MareHubOnClosed(msg.Exception));
        Mediator.Subscribe<HubReconnectedMessage>(this, (msg) => _ = SafeRunReconnected());
        Mediator.Subscribe<HubReconnectingMessage>(this, (msg) => MareHubOnReconnecting(msg.Exception));
        Mediator.Subscribe<RgpdConsentUpdatedMessage>(this, (msg) => OnRgpdConsentUpdated(msg.ConsentGiven));
        Mediator.Subscribe<AuthTokenRejectedMessage>(this, (msg) => OnAuthTokenRejected(msg.Reason));

        ServerState = ServerState.Offline;

        if (_dalamudUtil.IsLoggedIn)
        {
            DalamudUtilOnLogIn();
        }
    }

    public string AuthFailureMessage { get; private set; } = string.Empty;

    public Version CurrentClientVersion => _connectionDto?.CurrentClientVersion ?? new Version(0, 0, 0);

    public string DisplayName => _connectionDto?.User.AliasOrUID ?? string.Empty;

    public bool IsConnected => ServerState == ServerState.Connected;

    public bool IsCurrentVersion => (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0)) >= (_connectionDto?.CurrentClientVersion ?? new Version(0, 0, 0, 0));

    public int OnlineUsers => SystemInfoDto.OnlineUsers;

    public bool ServerAlive => ServerState is ServerState.Connected or ServerState.RateLimited or ServerState.Unauthorized or ServerState.Disconnected;

    public ServerInfo ServerInfo => _connectionDto?.ServerInfo ?? new ServerInfo();

    public ServerState ServerState
    {
        get => _serverState;
        private set
        {
            Logger.LogDebug("New ServerState: {value}, prev ServerState: {_serverState}", value, _serverState);
            _serverState = value;
        }
    }

    public SystemInfoDto SystemInfoDto { get; private set; } = new();

    public string UID => _connectionDto?.User.UID ?? string.Empty;

    public string AccountScope => UID is { Length: > 0 } uid ? _connectedServerUri + "|" + uid.ToUpperInvariant() : string.Empty;

    public async Task<bool> CheckClientHealth()
    {
        return await _mareHub!.InvokeAsync<bool>(nameof(CheckClientHealth)).ConfigureAwait(false);
    }

    public async Task CreateConnections()
    {
        Logger.LogDebug("CreateConnections called");
        _notificationTracker.OnConnecting();

        // Aucune donnée ne part vers le serveur tant que le consentement n'est pas valide.
        if (!_configService.Current.HasValidRgpdConsent())
        {
            Logger.LogInformation("Not creating Connection, RGPD consent missing or outdated");
            _connectionDto = null;
            await StopConnection(ServerState.Disconnected).ConfigureAwait(false);
            await _connectionCancellationTokenSource.CancelAsync().ConfigureAwait(false);
            return;
        }

        if (_serverManager.CurrentServer.FullPause)
        {
            Logger.LogInformation("Not recreating Connection, paused");
            _connectionDto = null;
            await StopConnection(ServerState.Disconnected).ConfigureAwait(false);
            await _connectionCancellationTokenSource.CancelAsync().ConfigureAwait(false);
            return;
        }

        var secretKey = _serverManager.GetSecretKey(out bool multi);
        if (multi)
        {
            Logger.LogWarning("Multiple secret keys for current character");
            _connectionDto = null;
            Mediator.Publish(new NotificationMessage(Loc.Get("CompactUi.Status.MultiChara.Title"), Loc.Get("CompactUi.ServerErrors.MultiChara"),
                NotificationType.Error));
            await StopConnection(ServerState.MultiChara).ConfigureAwait(false);
            await _connectionCancellationTokenSource.CancelAsync().ConfigureAwait(false);
            return;
        }

        if (secretKey == null)
        {
            Logger.LogWarning("No secret key set for current character");
            _connectionDto = null;
            await StopConnection(ServerState.NoSecretKey).ConfigureAwait(false);
            await _connectionCancellationTokenSource.CancelAsync().ConfigureAwait(false);
            return;
        }

        await StopConnection(ServerState.Disconnected).ConfigureAwait(false);

        Logger.LogInformation("Recreating Connection");
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Informational,
            $"Starting Connection to {_serverManager.CurrentServer.ServerName}")));

        _ = _connectionCancellationTokenSource.CancelAsync();
        _connectionCancellationTokenSource.Dispose();
        _connectionCancellationTokenSource = new CancellationTokenSource();
        var token = _connectionCancellationTokenSource.Token;
        bool hubRejectionRetried = false;
        while (ServerState is not ServerState.Connected && !token.IsCancellationRequested)
        {
            AuthFailureMessage = string.Empty;

            await StopConnection(ServerState.Disconnected).ConfigureAwait(false);
            ServerState = ServerState.Connecting;

            try
            {
                Logger.LogDebug("Building connection");

                try
                {
                    await _tokenProvider.GetOrUpdateToken(token).ConfigureAwait(false);
                }
                catch (MareAuthFailureException ex)
                {
                    AuthFailureMessage = ex.Reason;
                    throw new HttpRequestException("Error during authentication", ex, System.Net.HttpStatusCode.Unauthorized);
                }

                while (!await _dalamudUtil.GetIsPlayerPresentAsync().ConfigureAwait(false) && !token.IsCancellationRequested)
                {
                    Logger.LogDebug("Player not loaded in yet, waiting");
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested) break;

                _connectedServerUri = _serverManager.CurrentApiUrl;
                _mareHub = await _hubFactory.GetOrCreate(token).ConfigureAwait(false);

                BeginBootstrap();

                InitializeApiHooks();

                await _mareHub.StartAsync(token).ConfigureAwait(false);

                _connectionDto = await GetConnectionDtoInternal(publishConnected: false).ConfigureAwait(false);

                var currentClientVer = Assembly.GetExecutingAssembly().GetName().Version!;

                if (_connectionDto.ServerVersion != IMareHub.ApiVersion)
                {
                    if (_connectionDto.CurrentClientVersion > currentClientVer)
                    {
                        var currentVer = currentClientVer.ToString();
                        var requiredVer = _connectionDto.CurrentClientVersion.ToString();
                        Mediator.Publish(new DualNotificationMessage(Loc.Get("Notification.Toast.ClientIncompatible.Title"),
                            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Toast.ClientIncompatible.Body"), currentVer, requiredVer),
                            NotificationType.Error));
                        _notificationTracker.Upsert(NotificationEntry.ClientIncompatible(currentVer, requiredVer));
                    }
                    else
                    {
                        Mediator.Publish(new DualNotificationMessage(Loc.Get("CompactUi.UidStatus.VersionMismatch"),
                            Loc.Get("CompactUi.ServerErrors.VersionMismatch"),
                            NotificationType.Error));
                    }
                    await StopConnection(ServerState.VersionMisMatch).ConfigureAwait(false);
                    return;
                }

                ServerState = ServerState.Connected;
                _notificationTracker.OnConnected(AccountScope);
                ReportLatestVersion(currentClientVer, _connectionDto.CurrentClientVersion);

                if (_dalamudUtil.HasModifiedGameFiles)
                {
                    Logger.LogWarning("Detected modified game files on connection");
#if false
                        Mediator.Publish(new NotificationMessage("Modified Game Files detected",
                            "Dalamud has reported modified game files in your FFXIV installation. " +
                            "You will be able to connect, but the synchronization functionality might be (partially) broken. " +
                            "Exit the game and repair it through XIVLauncher to get rid of this message.",
                            NotificationType.Error, TimeSpan.FromSeconds(15)));
#endif
                }

                await LoadBootstrapPairs().ConfigureAwait(false);
                _pairManager.ApplyPendingCharacterData();

                DrainBootstrapCallbacks();

                Mediator.Publish(new ConnectedMessage(_connectionDto));
            _ = RefusePairRequestsWhenDiscoveryIsOffAsync(_connectionCancellationTokenSource.Token);
            }
            catch (OperationCanceledException)
            {
                Logger.LogWarning("Connection attempt cancelled");
                return;
            }
            catch (HttpRequestException ex)
            {
                Logger.LogWarning(ex, "HttpRequestException on Connection");

                if (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    if (ex.InnerException is not MareAuthFailureException)
                    {
                        _tokenProvider.ReportRejected();
                        if (_tokenProvider.HasStaleToken())
                        {
                            ServerState = ServerState.Reconnecting;
                            if (hubRejectionRetried)
                                await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(5, 20)), token).ConfigureAwait(false);
                            hubRejectionRetried = true;
                            continue;
                        }
                    }

                    await StopConnection(ServerState.Unauthorized).ConfigureAwait(false);
                    return;
                }

                ServerState = ServerState.Reconnecting;
                Logger.LogInformation("Failed to establish connection, retrying");
                await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(5, 20)), token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogWarning(ex, "InvalidOperationException on connection");
                await StopConnection(ServerState.Disconnected).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Exception on Connection");

                if (HubAuthRejection.IsUnauthorized(ex))
                    _tokenProvider.ReportRejected();

                Logger.LogInformation("Failed to establish connection, retrying");
                await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(5, 20)), token).ConfigureAwait(false);
            }
        }
    }


    private void ReportLatestVersion(Version current, Version latest)
    {
        if (latest <= current)
        {
            _announcedClientVersion = null;
            _notificationTracker.Remove(NotificationCategory.System, NotificationEntry.ClientOutdatedId);
            return;
        }

        if (latest == _announcedClientVersion) return;
        _announcedClientVersion = latest;
        Mediator.Publish(new DualNotificationMessage(Loc.Get("Notification.Toast.ClientOutdated.Title"),
            string.Format(CultureInfo.CurrentCulture, Loc.Get("Notification.Toast.ClientOutdated.Body"), current, latest),
            NotificationType.Warning, TimeSpan.FromSeconds(15)));
        _notificationTracker.Upsert(NotificationEntry.ClientOutdated(current.ToString(), latest.ToString()));
    }

    public Task<ConnectionDto> GetConnectionDto() => GetConnectionDtoInternal(true);

    private async Task<ConnectionDto> GetConnectionDtoInternal(bool publishConnected)
    {
        var dto = await _mareHub!.InvokeAsync<ConnectionDto>(nameof(GetConnectionDto)).ConfigureAwait(false);
        if (publishConnected) Mediator.Publish(new ConnectedMessage(dto));
        return dto;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _healthCheckTokenSource?.Cancel();
        _connectionCancellationTokenSource.Cancel();
        _ = Task.Run(async () => await StopConnection(ServerState.Disconnected).ConfigureAwait(false));
    }

    private async Task ClientHealthCheck(CancellationToken ct)
    {
        // 15s : sweet spot WebSocket. Passe la plupart des middleboxes/NAT mobiles
        // (timeout typique 30s+) sans cramer de la bande passante inutile.
        int consecutiveFailures = 0;
        const int maxFailuresBeforeReconnect = 2; // ~30s de silence avant de forcer

        while (!ct.IsCancellationRequested && _mareHub != null)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _mareHub == null) break;
            
            if (ServerState != ServerState.Connected)
            {
                consecutiveFailures = 0;
                continue;
            }

            try
            {
                Logger.LogDebug("Checking Client Health State");
                bool healthy = await CheckClientHealth().ConfigureAwait(false);
                if (healthy)
                {
                    consecutiveFailures = 0;
                    continue;
                }

                consecutiveFailures++;
                Logger.LogWarning("Health check unhealthy ({count}/{max}) alors que Connected", consecutiveFailures, maxFailuresBeforeReconnect);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                Logger.LogWarning(ex, "Health check ping échoué ({count}/{max}) alors que Connected", consecutiveFailures, maxFailuresBeforeReconnect);
            }

            // Mort silencieuse de la connexion que le keepalive SignalR n'a pas encore détectée :
            // on force une reconnexion propre au lieu de laisser la boucle mourir sans rien faire.
            if (consecutiveFailures >= maxFailuresBeforeReconnect)
            {
                Logger.LogWarning("Health check en échec {count}× — forçage d'une reconnexion", consecutiveFailures);
                _ = Task.Run(() => CreateConnections());
                break;
            }
        }
    }

    private void DalamudUtilOnLogIn()
    {
        _ = Task.Run(() => CreateConnections());
    }

    private void OnRgpdConsentUpdated(bool consentGiven)
    {
        if (consentGiven && !_dalamudUtil.IsLoggedIn) return;

        // Consentement retiré : CreateConnections coupe la session au lieu d'en ouvrir une.
        _ = Task.Run(async () =>
        {
            try
            {
                await CreateConnections().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to apply RGPD consent change to the connection");
            }
        });
    }

    private void DalamudUtilOnLogOut()
    {
        _ = Task.Run(async () => await StopConnection(ServerState.Disconnected).ConfigureAwait(false));
        ServerState = ServerState.Offline;
    }

    private void OnAuthTokenRejected(string reason)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                AuthFailureMessage = reason;
                await StopConnection(ServerState.Unauthorized).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Arrêt de la connexion échoué après le refus du renouvellement du jeton");
            }
        });
    }

    private void InitializeApiHooks()
    {
        if (_mareHub == null) return;

        Logger.LogDebug("Initializing data");
        OnDownloadReady((guid) => _ = Client_DownloadReady(guid));
        OnReceiveServerMessage((sev, msg) => _ = Client_ReceiveServerMessage(sev, msg));
        OnReceiveBroadcast((dto) => _ = Client_ReceiveBroadcast(dto));
        OnForceDisconnect((reason) => _ = Client_ForceDisconnect(reason));
        OnUpdateSystemInfo((dto) => _ = Client_UpdateSystemInfo(dto));
        OnKeepAlive((padding) => _ = Client_KeepAlive(padding));
        OnUserSendOffline((dto) => _ = Client_UserSendOffline(dto));
        OnUserAddClientPair((dto) => _ = Client_UserAddClientPair(dto));
        OnReceivePairRequest((dto) => _ = Client_ReceivePairRequest(dto));
        OnPairRequestAccepted((dto) => _ = Client_PairRequestAccepted(dto));
        OnFilesReUploadRequested((hashes) => _ = Client_FilesReUploadRequested(hashes));
        OnUserReceiveCharacterData((dto) => _ = Client_UserReceiveCharacterData(dto));
        OnUserRemoveClientPair(dto => _ = Client_UserRemoveClientPair(dto));
        OnUserSendOnline(dto => _ = Client_UserSendOnline(dto));
        OnUserUpdateOtherPairPermissions(dto => _ = Client_UserUpdateOtherPairPermissions(dto));
        OnUserUpdateSelfPairPermissions(dto => _ = Client_UserUpdateSelfPairPermissions(dto));
        OnUserUpdateDefaultPermissions(dto => _ = Client_UserUpdateDefaultPermissions(dto));
        OnUpdateUserIndividualPairStatusDto(dto => _ = Client_UpdateUserIndividualPairStatusDto(dto));
        OnUserReceiveUploadStatus(dto => _ = Client_UserReceiveUploadStatus(dto));
        OnUserUpdateProfile(dto => _ = Client_UserUpdateProfile(dto));
        OnUserTypingState(dto => _ = Client_UserTypingState(dto));
        OnGroupChangePermissions((dto) => _ = Client_GroupChangePermissions(dto));
        OnGroupDelete((dto) => _ = Client_GroupDelete(dto));
        OnGroupPairChangeUserInfo((dto) => _ = Client_GroupPairChangeUserInfo(dto));
        OnGroupPairJoined((dto) => _ = Client_GroupPairJoined(dto));
        OnGroupPairLeft((dto) => _ = Client_GroupPairLeft(dto));
        OnGroupSendFullInfo((dto) => _ = Client_GroupSendFullInfo(dto));
        OnGroupSendInfo((dto) => _ = Client_GroupSendInfo(dto));
        OnGroupPairChangePermissions((dto) => _ = Client_GroupPairChangePermissions(dto));
        OnGposeLobbyJoin((dto) => _ = Client_GposeLobbyJoin(dto));
        OnGposeLobbyLeave((dto) => _ = Client_GposeLobbyLeave(dto));
        OnGposeLobbyPushCharacterData((dto) => _ = Client_GposeLobbyPushCharacterData(dto));
        OnGposeLobbyPushPoseData((dto, data) => _ = Client_GposeLobbyPushPoseData(dto, data));
        OnGposeLobbyPushWorldData((dto, data) => _ = Client_GposeLobbyPushWorldData(dto, data));
        OnStageEditSessionUpdate((dto) => _ = Client_StageEditSessionUpdate(dto));
        OnGroupSendProfile((dto) => _ = Client_GroupSendProfile(dto));
        OnQuestSessionJoin((userData) => _ = Client_QuestSessionJoin(userData));
        OnQuestSessionLeave((userData) => _ = Client_QuestSessionLeave(userData));
        OnQuestSessionStateUpdate((sender, state) => _ = Client_QuestSessionStateUpdate(sender, state));
        OnQuestSessionEventTriggered((sender, trigger) => _ = Client_QuestSessionEventTriggered(sender, trigger));
        OnQuestSessionBranchingChoice((sender, choice) => _ = Client_QuestSessionBranchingChoice(sender, choice));
        OnMcdfShareReceived((ownerUid, description) => _ = Client_McdfShareReceived(ownerUid, description));
        OnEstablishmentAffiliationRequested((dto) => _ = Client_EstablishmentAffiliationRequested(dto));
        OnEstablishmentAffiliationResponded((dto) => _ = Client_EstablishmentAffiliationResponded(dto));

        _healthCheckTokenSource?.Cancel();
        _healthCheckTokenSource?.Dispose();
        _healthCheckTokenSource = new CancellationTokenSource();
        _ = ClientHealthCheck(_healthCheckTokenSource.Token);

        _filesReportMissingUnsupported = false;
        _initialized = true;
    }
    
    // Sans le module Découverte, personne ne traite les demandes d'ami reçues : le serveur les refuse à l'envoi.
    private async Task RefusePairRequestsWhenDiscoveryIsOffAsync(CancellationToken token)
    {
        if (_modules.IsEnabled(ModuleId.Discovery)) return;
        try
        {
            await Task.Delay(Random.Shared.Next(2000, 8000), token).ConfigureAwait(false);
            if (!IsConnected) return;
            await UserSetPairRequestsAllowed(false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogDebug(ex, "Could not refuse pair requests on the server");
        }
        catch (OperationCanceledException)
        {
            Logger.LogTrace("Pair request refusal skipped: connection cancelled");
        }
    }

    private async Task LoadBootstrapPairs()
    {
        var pairedClientsTask = UserGetPairedClients();
        var groupsTask = GroupsGetAll();
        var onlinePairsTask = UserGetOnlinePairs();

        await Task.WhenAll(pairedClientsTask, groupsTask, onlinePairsTask).ConfigureAwait(false);

        var pairedClients = await pairedClientsTask.ConfigureAwait(false);
        var allGroups = await groupsTask.ConfigureAwait(false);
        var onlinePairs = await onlinePairsTask.ConfigureAwait(false);
        _pairManager.ApplyBootstrapSnapshot(allGroups, pairedClients, onlinePairs);
    }

    private void MareHubOnClosed(Exception? arg)
    {
        _healthCheckTokenSource?.Cancel();
        Mediator.Publish(new DisconnectedMessage());
        ServerState = ServerState.Offline;
        if (arg != null)
        {
            Logger.LogWarning(arg, "Connection closed");
        }
        else
        {
            Logger.LogInformation("Connection closed");
        }
    }
    
    private async Task SafeRunReconnected()
    {
        try
        {
            await MareHubOnReconnected().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Unhandled exception escaped MareHubOnReconnected internal try/catch");
        }
    }

    private async Task MareHubOnReconnected()
    {
        ServerState = ServerState.Reconnecting;
        BeginBootstrap();
        try
        {
            InitializeApiHooks();
            _connectionDto = await GetConnectionDtoInternal(publishConnected: false).ConfigureAwait(false);
            if (_connectionDto.ServerVersion != IMareHub.ApiVersion)
            {
                await StopConnection(ServerState.VersionMisMatch).ConfigureAwait(false);
                return;
            }
            ServerState = ServerState.Connected;
            _notificationTracker.OnConnected(AccountScope);
            await LoadBootstrapPairs().ConfigureAwait(false);
            _pairManager.ApplyPendingCharacterData();
            DrainBootstrapCallbacks();
            Mediator.Publish(new ConnectedMessage(_connectionDto));
            _ = RefusePairRequestsWhenDiscoveryIsOffAsync(_connectionCancellationTokenSource.Token);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failure to obtain data after reconnection, restarting full connection cycle");
            await StopConnection(ServerState.Disconnected).ConfigureAwait(false);

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    await CreateConnections().ConfigureAwait(false);
                }
                catch (Exception innerEx)
                {
                    Logger.LogWarning(innerEx, "Auto-retry CreateConnections after failed reconnect threw");
                }
            });
        }
    }

    private void MareHubOnReconnecting(Exception? arg)
    {
        _doNotNotifyOnNextInfo = true;
        _healthCheckTokenSource?.Cancel();
        ServerState = ServerState.Reconnecting;
        Logger.LogWarning(arg, "Connection closed... Reconnecting");
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Warning,
            $"Connection interrupted, reconnecting to {_serverManager.CurrentServer.ServerName}")));

    }

    private async Task StopConnection(ServerState state)
    {
        ServerState = ServerState.Disconnecting;

        if (_bootstrapInProgress)
        {
            AbortBootstrap();
        }

        Logger.LogInformation("Stopping existing connection");
        await _hubFactory.DisposeHubAsync().ConfigureAwait(false);

        if (_mareHub is not null)
        {
            Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Informational,
                $"Stopping existing connection to {_serverManager.CurrentServer.ServerName}")));

            _initialized = false;
            if (_healthCheckTokenSource is not null)
            {
                try
                {
                    await _healthCheckTokenSource.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // ignoré
                }
            }
            Mediator.Publish(new DisconnectedMessage());
            _mareHub = null;
            _connectionDto = null;
        }

        ServerState = state;
    }
}
#pragma warning restore MA0040