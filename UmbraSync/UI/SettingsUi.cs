using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using UmbraSync.API.Data;
using UmbraSync.API.Data.Comparer;
using UmbraSync.FileCache;
using UmbraSync.Interop.Ipc;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Modules;
using UmbraSync.Modules.ChatPlus.Services;
using UmbraSync.Modules.ChatPlus.UI;
using UmbraSync.Modules.Discovery.Services;
using UmbraSync.Modules.Rp.UI;
using UmbraSync.Modules.Rp.WebAPI;
using UmbraSync.PlayerData.Handlers;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Network;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.WebAPI;
using UmbraSync.WebAPI.Files;
using UmbraSync.WebAPI.Files.Models;
using UmbraSync.WebAPI.SignalR.Utils;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public class SettingsUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private bool _vanityModalOpen;
    private string _vanityInput = string.Empty;
    private readonly IpcManager _ipcManager;
    private readonly IpcProvider _ipcProvider;
    private readonly CacheMonitor _cacheMonitor;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly UmbraConfigService _configService;
    private readonly ConcurrentDictionary<GameObjectHandler, ConcurrentDictionary<string, FileDownloadStatus>> _currentDownloads = new();
    private readonly FileCompactor _fileCompactor;
    private readonly FileUploadManager _fileTransferManager;
    private readonly FileTransferOrchestrator _fileTransferOrchestrator;
    private readonly FileCacheManager _fileCacheManager;
    private readonly StorageRelocationService _storageRelocation;
    private StorageFolderIssue _storageRelocationIssue = StorageFolderIssue.None;
    private readonly PairManager _pairManager;
    private readonly GuiHookService _guiHookService;
    private readonly AutoDetectSuppressionService? _autoDetectSuppressionService;
    private readonly NearbyDiscoveryService? _nearbyDiscoveryService;
    private readonly NearbyPendingService? _nearbyPendingService;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly AccountRegistrationService _registerService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiShared;
    private readonly ChatTypingDetectionService? _chatTypingDetectionService;
    private readonly AshfallConnectService? _ashfallConnect;
    private AshfallConnectService.MyStatusResult? _ashfallStatus;
    private DateTime _ashfallStatusFetchedAt = DateTime.MinValue;
    private bool _ashfallStatusLoading;
    private static readonly TimeSpan AshfallStatusTtl = TimeSpan.FromSeconds(30);
    private readonly RgpdDataService _rgpdDataService;
    private readonly EstablishmentConfigService _establishmentConfigService;
    private readonly MareConfiguration.CharaDataConfigService _charaDataConfigService;
    private readonly Services.CharaData.ShareKeyring _shareKeyring;
    private readonly NetworkDiagnosticService _networkDiagnostic;
    private bool _rgpdDeleteConfirmShown;
    private bool _rgpdServerDeleteConfirmShown;
    private bool _rgpdRevokeConfirmShown;
    private string? _rgpdExportStatusMessage;
    private string? _rgpdDeleteStatusMessage;
    private string _rgpdServerDeleteTypedConfirmation = string.Empty;
    private static readonly string DtrDefaultPreviewText = DtrEntry.DefaultGlyph + " 123";
    private bool _deleteAccountPopupModalShown = false;
    private bool _emoteColorPaletteOpen = false;
    private bool _hrpColorPaletteOpen = false;
    private bool _yellShoutColorPaletteOpen = false;
    private string _targetSoundPairSearch = string.Empty;
    private string _targetSoundGroupSearch = string.Empty;
    private string _lastTab = string.Empty;
    private int _activeSettingsTab;

    public void ShowAutoDetectTab() => _activeSettingsTab = 4;
    private bool? _notesSuccessfullyApplied = null;
    private bool _overwriteExistingLabels = false;
    private bool _readClearCache = false;
    private volatile StorageClearProgress? _clearProgress;
    private readonly ActivityBanner _clearBanner = new();
    private int _clearBannerFrame;

    private sealed record StorageClearProgress(int Deleted, int Processed, int Total, long FreedBytes, bool Completed = false);
    private CancellationTokenSource? _validationCts;
    private Task<List<FileCacheEntity>>? _validationTask;
    private bool _wasOpen = false;
    private readonly IProgress<(int, int, FileCacheEntity)> _validationProgress;
    private (int, int, FileCacheEntity) _currentProgress;

    private bool _registrationInProgress = false;
    private bool _registrationSuccess = false;
    private string? _registrationMessage;
    private int _serverConfigTab = 0;
    private bool _importResultPopupShown;
    private List<(string Name, bool Imported, string Reason)> _importResults = [];
    private readonly HashSet<int> _hoveredSecretKeys = [];
    private readonly PenumbraPrecacheService _precacheService;
    private readonly ModulesConfigService _modulesConfigService;
    private readonly IModuleRegistry _moduleRegistry;
    private readonly HousingContentStore _housingContentStore;
    private const float SettingsSidebarWidth = 140f;
    private const int PrivacySettingsTab = 7;
    private readonly SideRail _settingsRail = new();
    private string _settingsSearch = string.Empty;

    private static readonly string[] SettingsLabelKeys = [
        "Settings.Section.General.Title",
        "Settings.Section.Performance.Title",
        "Settings.Section.Storage.Title",
        "Settings.Section.Transfers.Title",
        "Settings.Section.AutoDetect.Title",
        "Settings.Section.Chat.Title",
        "Settings.Section.Account.Title",
        "Settings.Section.Privacy.Title",
        "Settings.Section.Modules.Title",
        "Settings.Section.Advanced.Title",
        "Settings.Section.About.Title",
    ];
    private static readonly FontAwesomeIcon[] SettingsIcons = [
        FontAwesomeIcon.Cog, FontAwesomeIcon.Bolt, FontAwesomeIcon.Database,
        FontAwesomeIcon.Retweet, FontAwesomeIcon.BroadcastTower, FontAwesomeIcon.Comment,
        FontAwesomeIcon.UserCircle, FontAwesomeIcon.ShieldAlt, FontAwesomeIcon.Cubes,
        FontAwesomeIcon.Wrench, FontAwesomeIcon.InfoCircle
    ];
    private static readonly string[] SettingsDescriptionKeys = [
        "Settings.Section.General.Desc",
        "Settings.Section.Performance.Desc",
        "Settings.Section.Storage.Desc",
        "Settings.Section.Transfers.Desc",
        "Settings.Section.AutoDetect.Desc",
        "Settings.Section.Chat.Desc",
        "Settings.Section.Account.Desc",
        "Settings.Section.Privacy.Desc",
        "Settings.Section.Modules.Desc",
        "Settings.Section.Advanced.Desc",
        "Settings.Section.About.Desc",
    ];

    public SettingsUi(ILogger<SettingsUi> logger,
        UiSharedService uiShared, UmbraConfigService configService,
        PairManager pairManager, GuiHookService guiHookService,
        ServerConfigurationManager serverConfigurationManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        MareMediator mediator, PerformanceCollectorService performanceCollector,
        FileUploadManager fileTransferManager,
        FileTransferOrchestrator fileTransferOrchestrator,
        FileCacheManager fileCacheManager,
        StorageRelocationService storageRelocation,
        FileCompactor fileCompactor, ApiController apiController,
        IpcManager ipcManager, IpcProvider ipcProvider, CacheMonitor cacheMonitor,
        DalamudUtilService dalamudUtilService, AccountRegistrationService registerService,
        PenumbraPrecacheService precacheService,
        RgpdDataService gdprDataService, EstablishmentConfigService establishmentConfigService,
        MareConfiguration.CharaDataConfigService charaDataConfigService,
        Services.CharaData.ShareKeyring shareKeyring,
        NetworkDiagnosticService networkDiagnostic,
        ModulesConfigService modulesConfigService, IModuleRegistry moduleRegistry,
        HousingContentStore housingContentStore,
        ChatTypingDetectionService? chatTypingDetectionService = null,
        AutoDetectSuppressionService? autoDetectSuppressionService = null,
        NearbyDiscoveryService? nearbyDiscoveryService = null,
        NearbyPendingService? nearbyPendingService = null,
        AshfallConnectService? ashfallConnect = null) : base(logger, mediator, "Umbra Settings", performanceCollector)
    {
        _ashfallConnect = ashfallConnect;
        _configService = configService;
        _pairManager = pairManager;
        _guiHookService = guiHookService;
        _serverConfigurationManager = serverConfigurationManager;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _performanceCollector = performanceCollector;
        _fileTransferManager = fileTransferManager;
        _fileTransferOrchestrator = fileTransferOrchestrator;
        _fileCacheManager = fileCacheManager;
        _storageRelocation = storageRelocation;
        _apiController = apiController;
        _ipcManager = ipcManager;
        _ipcProvider = ipcProvider;
        _cacheMonitor = cacheMonitor;
        _dalamudUtilService = dalamudUtilService;
        _registerService = registerService;
        _autoDetectSuppressionService = autoDetectSuppressionService;
        _nearbyDiscoveryService = nearbyDiscoveryService;
        _nearbyPendingService = nearbyPendingService;
        _fileCompactor = fileCompactor;
        _uiShared = uiShared;
        _precacheService = precacheService;
        _modulesConfigService = modulesConfigService;
        _moduleRegistry = moduleRegistry;
        _housingContentStore = housingContentStore;
        _chatTypingDetectionService = chatTypingDetectionService;
        _rgpdDataService = gdprDataService;
        _establishmentConfigService = establishmentConfigService;
        _charaDataConfigService = charaDataConfigService;
        _shareKeyring = shareKeyring;
        _networkDiagnostic = networkDiagnostic;
        AllowClickthrough = false;
        AllowPinning = false;
        _validationProgress = new Progress<(int, int, FileCacheEntity)>(v => _currentProgress = v);

        SizeConstraints = new WindowSizeConstraints()
        {
            MinimumSize = new Vector2(420, 400),
            MaximumSize = new Vector2(900, 2000),
        };

        Mediator.Subscribe<OpenSettingsUiMessage>(this, (_) => Toggle());
        Mediator.Subscribe<RgpdDataExportReadyMessage>(this, (msg) =>
            _rgpdExportStatusMessage = string.IsNullOrEmpty(msg.ExportPath)
                ? Loc.Get("Settings.Privacy.Export.Failed")
                : string.Format(CultureInfo.InvariantCulture, Loc.Get("Settings.Privacy.Export.Success"), msg.ExportPath));
        Mediator.Subscribe<RgpdLocalDataDeletionCompleteMessage>(this, (_) =>
            _rgpdDeleteStatusMessage = Loc.Get("Settings.Privacy.Delete.Done"));
        Mediator.Subscribe<SwitchToIntroUiMessage>(this, (_) => IsOpen = false);
        Mediator.Subscribe<CutsceneStartMessage>(this, (_) => UiSharedService_GposeStart());
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) => UiSharedService_GposeEnd());
        Mediator.Subscribe<CharacterDataCreatedMessage>(this, (msg) => LastCreatedCharacterData = msg.CharacterData);
        Mediator.Subscribe<DownloadStartedMessage>(this, (msg) => _currentDownloads[msg.DownloadId] = msg.DownloadStatus);
        Mediator.Subscribe<DownloadFinishedMessage>(this, (msg) => _currentDownloads.TryRemove(msg.DownloadId, out _));
    }

    public CharacterData? LastCreatedCharacterData { private get; set; }

    protected override void DrawInternal()
    {
        DrawSettingsContent();
    }

    public void DrawInline()
    {
        using (ImRaii.PushId("SettingsUiInline"))
        {
            DrawSettingsContent();
        }
    }

    public override void OnClose()
    {
        _uiShared.EditTrackerPosition = false;

        base.OnClose();
    }

    /// <summary>
    /// Vide le cache disque et rend compte du résultat : sans retour visible, l'utilisateur ne
    /// pouvait pas distinguer un vidage réussi d'un bouton qui n'avait rien fait. Un fichier
    /// verrouillé par le jeu est ignoré plutôt que d'interrompre le reste.
    /// </summary>
    private void ClearLocalStorage()
    {
        int deleted = 0;
        long freedBytes = 0;

        try
        {
            var files = new DirectoryInfo(_configService.Current.CacheFolder).GetFiles();
            for (int i = 0; i < files.Length; i++)
            {
                try
                {
                    var size = files[i].Length;
                    files[i].Delete();
                    deleted++;
                    freedBytes += size;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Cache file could not be deleted, skipped");
                }
                _clearProgress = new StorageClearProgress(deleted, i + 1, files.Length, freedBytes);
            }

            try
            {
                _cacheMonitor.ClearSubstStorage();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Subst storage could not be cleared, skipped");
            }

            _clearProgress = new StorageClearProgress(deleted, files.Length, files.Length, freedBytes, Completed: true);
            _logger.LogInformation("Local storage cleared: {count} file(s), {size} freed", deleted, UiSharedService.ByteToString(freedBytes));
        }
        catch (Exception ex)
        {
            _clearProgress = null;
            _logger.LogWarning(ex, "Clearing local storage failed");

            Mediator.Publish(new NotificationMessage(
                Loc.Get("Settings.Storage.ClearedTitle"),
                Loc.Get("Settings.Storage.ClearFailed"),
                UmbraSync.MareConfiguration.Models.NotificationType.Error,
                TimeSpan.FromSeconds(8)));
        }
    }

    private void DrawClearProgress()
    {
        int frame = ImGui.GetFrameCount();
        if (frame - _clearBannerFrame > 1) _clearBanner.Hide();
        bool wasVisible = _clearBanner.Opacity > 0f;
        _clearBannerFrame = frame;

        var progress = _clearProgress;
        ActivityBannerContent? content = null;
        if (progress is { Completed: true })
        {
            _clearProgress = null;
            if (wasVisible)
            {
                content = new ActivityBannerContent(FontAwesomeIcon.Trash, Loc.Get("Settings.Storage.Clearing.Done"),
                    Loc.Get("Settings.Storage.Clearing.Progress", progress.Deleted, progress.Total, UiSharedService.ByteToString(progress.FreedBytes)),
                    1f, Completed: true);
            }
        }
        else if (progress != null)
        {
            content = new ActivityBannerContent(FontAwesomeIcon.Trash, Loc.Get("Settings.Storage.Clearing.Title"),
                progress.Total == 0
                    ? Loc.Get("Settings.Storage.Clearing.Listing")
                    : Loc.Get("Settings.Storage.Clearing.Progress", progress.Deleted, progress.Total, UiSharedService.ByteToString(progress.FreedBytes)),
                progress.Total == 0 ? null : (float)progress.Processed / progress.Total);
        }

        _clearBanner.Update(content, ImGui.GetIO().DeltaTime);
        if (_clearBanner.Opacity <= 0f) return;

        ImGuiHelpers.ScaledDummy(4f);
        _clearBanner.DrawInline();
    }

    private async Task PushUidRequestsSettingAsync(bool allowed)
    {
        try
        {
            if (_apiController.IsConnected)
                await _apiController.UserSetPairRequestsAllowed(allowed).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Hors ligne ou serveur sans la méthode : reposé à la prochaine connexion
            _logger.LogDebug(ex, "Could not sync the UID pair request setting to the server");
        }
    }

    private void DrawBlockedTransfers()
    {
        _lastTab = "BlockedTransfers";
        UiSharedService.ColorTextWrapped(Loc.Get("Settings.Transfer.Current.Blocked.Description"), ImGuiColors.DalamudGrey);

        if (ImGui.BeginTable("TransfersTable", 2, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Blocked.Col.Hash"));
            ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Blocked.Col.ForbiddenBy"));

            ImGui.TableHeadersRow();

            foreach (var item in _fileTransferOrchestrator.ForbiddenTransfers)
            {
                ImGui.TableNextColumn();
                if (item is UploadFileTransfer transfer)
                {
                    ImGui.TextUnformatted(transfer.LocalFile);
                }
                else
                {
                    ImGui.TextUnformatted(item.Hash);
                }
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.ForbiddenBy);
            }
            ImGui.EndTable();
        }
    }

    private enum UploadingTextMode { Off, Normal, Large }

    private void DrawCurrentTransfers()
    {
        _lastTab = "Transfers";
        DrawSectionHeader(3);

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Transfer.Limits.Title"), FontAwesomeIcon.Download);

        int maxParallelDownloads = _configService.Current.ParallelDownloads;
        int downloadSpeedLimit = _configService.Current.DownloadSpeedLimitInBytes;

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.Get("Settings.Transfer.SpeedLimit"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Min(100 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X * 0.3f));
        if (ImGui.InputInt("###speedlimit", ref downloadSpeedLimit))
        {
            _configService.Current.DownloadSpeedLimitInBytes = downloadSpeedLimit;
            _configService.Save();
            Mediator.Publish(new DownloadLimitChangedMessage());
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Min(100 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X * 0.3f));
        _uiShared.DrawCombo("###speed", [DownloadSpeeds.Bps, DownloadSpeeds.KBps, DownloadSpeeds.MBps],
            (s) => s switch
            {
                DownloadSpeeds.Bps => "Byte/s",
                DownloadSpeeds.KBps => "KB/s",
                DownloadSpeeds.MBps => "MB/s",
                _ => throw new NotSupportedException()
            }, (s) =>
            {
                _configService.Current.DownloadSpeedType = s;
                _configService.Save();
                Mediator.Publish(new DownloadLimitChangedMessage());
            }, _configService.Current.DownloadSpeedType);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.Get("Settings.Transfer.SpeedLimit.NoLimit"));
        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        using (ImRaii.Disabled(_playerPerformanceConfigService.Current.LowSpecProfileEnabled))
        {
            if (ThemedSlider.Int(Loc.Get("Settings.Transfer.ParallelDownloads"), ref maxParallelDownloads, 1, 20))
            {
                _configService.Current.ParallelDownloads = maxParallelDownloads;
                _configService.Save();
            }
        }
        UiSharedService.AttachToolTip(Loc.Get("Settings.Transfer.ParallelDownloads.Help"));

        var cpuCount = Environment.ProcessorCount;
        var autoValue = Math.Clamp(_configService.Current.ParallelDownloads, 1, Math.Min(cpuCount, 4));
        int maxDecompThreads = Math.Max(0, _configService.Current.MaxDecompressionThreads);
        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        if (ThemedSlider.Int(Loc.Get("Settings.Transfer.DecompressionThreads"), ref maxDecompThreads, 0, cpuCount,
                minText: Loc.Get("Settings.Transfer.DecompressionThreads.AutoValue", autoValue)))
        {
            _configService.Current.MaxDecompressionThreads = maxDecompThreads;
            _configService.Save();
        }
        UiSharedService.AttachToolTip(Loc.Get("Settings.Transfer.DecompressionThreads.Help"));

        // Pairs simultanés : la limite d'application GPU, rangée avec les autres limites de parallélisme
        int maxConcurrentPairApplications = _configService.Current.MaxConcurrentPairApplications;
        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        if (ThemedSlider.Int(Loc.Get("Settings.Transfer.PairProcessing.MaxConcurrent"), ref maxConcurrentPairApplications, 1, 16))
        {
            _configService.Current.MaxConcurrentPairApplications = maxConcurrentPairApplications;
            _configService.Save();
            Mediator.Publish(new PairProcessingLimitChangedMessage());
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.PairProcessing.MaxConcurrent.Help")
            + UiSharedService.TooltipSeparator
            + Loc.Get("Settings.Transfer.PairProcessing.Description"));

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Transfer.Precache.Title"), FontAwesomeIcon.CloudUploadAlt);

        bool enablePenumbraPrecache = _configService.Current.EnablePenumbraPrecache;
        if (ToggleSwitch.Draw(Loc.Get("Settings.Transfer.Precache.Enable"), ref enablePenumbraPrecache))
        {
            _configService.Current.EnablePenumbraPrecache = enablePenumbraPrecache;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.Precache.Enable.Help"));

        using (ImRaii.Disabled(!enablePenumbraPrecache))
        {
            // Etat du pré-cache
            var runningText = _precacheService.IsUploading
                ? Loc.Get("Settings.Transfer.Precache.Status.Running")
                : Loc.Get("Settings.Transfer.Precache.Status.Idle");
            var bytesSoFar = _precacheService.BytesUploadedThisRun;
            if (bytesSoFar > 0)
            {
                ImGui.TextUnformatted(string.Format(Loc.Get("Settings.Transfer.Precache.Status.WithBytes"), runningText, UiSharedService.ByteToString(bytesSoFar)));
            }
            else
            {
                ImGui.TextUnformatted(string.Format(Loc.Get("Settings.Transfer.Precache.Status"), runningText));
            }

            // Dernier lancement
            if (_precacheService.LastRunEndUtc.HasValue || _precacheService.LastRunStartUtc.HasValue)
            {
                var last = (_precacheService.LastRunEndUtc ?? _precacheService.LastRunStartUtc)!.Value.ToLocalTime();
                ImGui.TextUnformatted(string.Format(Loc.Get("Settings.Transfer.Precache.LastRun"), last.ToString("g", Loc.CurrentCulture)));
            }

            // El famoso in progress
            if (!string.IsNullOrEmpty(_precacheService.StatusText))
            {
                UiSharedService.ColorTextWrapped(_precacheService.StatusText, ImGuiColors.DalamudGrey);
            }

            if (ImGui.Button(Loc.Get("Settings.Transfer.Precache.RunNow")))
            {
                _precacheService.TriggerManualPrecache();
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Transfer.Precache.RunNow.Help"));
        }

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Transfer.Ui.Title"), FontAwesomeIcon.WindowMaximize);

        bool showTransferWindow = _configService.Current.ShowTransferWindow;
        if (ToggleSwitch.Draw(Loc.Get("Settings.Transfer.Ui.ShowWindow"), ref showTransferWindow))
        {
            _configService.Current.ShowTransferWindow = showTransferWindow;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.Ui.ShowWindow.Help"));
        if (!_configService.Current.ShowTransferWindow) ImGui.BeginDisabled();
        ImGui.Indent();
        bool editTransferWindowPosition = _uiShared.EditTrackerPosition;
        if (ToggleSwitch.Draw(Loc.Get("Settings.Transfer.Ui.EditPosition"), ref editTransferWindowPosition))
        {
            _uiShared.EditTrackerPosition = editTransferWindowPosition;
        }
        ImGui.Unindent();
        if (!_configService.Current.ShowTransferWindow) ImGui.EndDisabled();

        bool showTransferBars = _configService.Current.ShowTransferBars;
        if (ToggleSwitch.Draw(Loc.Get("Settings.Transfer.Ui.ShowBars"), ref showTransferBars))
        {
            _configService.Current.ShowTransferBars = showTransferBars;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.Ui.ShowBars.Help"));

        if (!showTransferBars) ImGui.BeginDisabled();
        ImGui.Indent();
        bool transferBarShowText = _configService.Current.TransferBarsShowText;
        if (ToggleSwitch.Draw(Loc.Get("Settings.Transfer.Ui.ShowText"), ref transferBarShowText))
        {
            _configService.Current.TransferBarsShowText = transferBarShowText;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.Ui.ShowText.Help"));
        int transferBarWidth = _configService.Current.TransferBarsWidth;
        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        if (ThemedSlider.Int(Loc.Get("Settings.Transfer.Ui.BarWidth"), ref transferBarWidth, 0, 500))
        {
            if (transferBarWidth < 10)
                transferBarWidth = 10;
            _configService.Current.TransferBarsWidth = transferBarWidth;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.Ui.BarWidth.Help"));
        int transferBarHeight = _configService.Current.TransferBarsHeight;
        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        if (ThemedSlider.Int(Loc.Get("Settings.Transfer.Ui.BarHeight"), ref transferBarHeight, 0, 50))
        {
            if (transferBarHeight < 2)
                transferBarHeight = 2;
            _configService.Current.TransferBarsHeight = transferBarHeight;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.Ui.BarHeight.Help"));
        ImGui.Unindent();
        if (!showTransferBars) ImGui.EndDisabled();

        // Texte « Envoi en cours » : un seul choix à trois états au lieu de deux interrupteurs imbriqués
        UploadingTextMode uploadingMode;
        if (!_configService.Current.ShowUploading) uploadingMode = UploadingTextMode.Off;
        else if (_configService.Current.ShowUploadingBigText) uploadingMode = UploadingTextMode.Large;
        else uploadingMode = UploadingTextMode.Normal;
        ImGui.SetNextItemWidth(MathF.Min(200 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        _uiShared.DrawCombo(Loc.Get("Settings.Transfer.Ui.Uploading") + "##uploadingText",
            [UploadingTextMode.Off, UploadingTextMode.Normal, UploadingTextMode.Large],
            (m) => Loc.Get("Settings.Transfer.Ui.Uploading." + m),
            (m) =>
            {
                _configService.Current.ShowUploading = m != UploadingTextMode.Off;
                _configService.Current.ShowUploadingBigText = m == UploadingTextMode.Large;
                _configService.Save();
            }, uploadingMode);
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.Ui.Uploading.Help"));

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Transfer.Current.Title"), FontAwesomeIcon.ExchangeAlt);

        if (ImGui.BeginTabBar("TransfersTabBar"))
        {
            if (_apiController.ServerState is ServerState.Connected && ImGui.BeginTabItem(Loc.Get("Settings.Transfer.Current.Tab.Transfers") + "###transfersTabCurrent"))
            {
                ImGui.TextUnformatted(Loc.Get("Settings.Transfer.Current.Uploads"));
                if (ImGui.BeginTable("UploadsTable", 3))
                {
                    ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Col.File"));
                    ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Col.Uploaded"));
                    ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Col.Size"));
                    ImGui.TableHeadersRow();
                    foreach (var transfer in _fileTransferManager.CurrentUploads.ToArray())
                    {
                        var color = UiSharedService.UploadColor((transfer.Transferred, transfer.Total));
                        var col = ImRaii.PushColor(ImGuiCol.Text, color);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(transfer.Hash);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(UiSharedService.ByteToString(transfer.Transferred));
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(UiSharedService.ByteToString(transfer.Total));
                        col.Dispose();
                        ImGui.TableNextRow();
                    }

                    ImGui.EndTable();
                }
                ImGui.Separator();
                ImGui.TextUnformatted(Loc.Get("Settings.Transfer.Current.Downloads"));
                if (ImGui.BeginTable("DownloadsTable", 4))
                {
                    ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Col.User"));
                    ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Col.Server"));
                    ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Col.Files"));
                    ImGui.TableSetupColumn(Loc.Get("Settings.Transfer.Current.Col.Download"));
                    ImGui.TableHeadersRow();

                    foreach (var transfer in _currentDownloads.ToArray())
                    {
                        var userName = transfer.Key.Name;
                        foreach (var entry in transfer.Value)
                        {
                            var color = UiSharedService.UploadColor((entry.Value.TransferredBytes, entry.Value.TotalBytes));
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(userName);
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(entry.Key);
                            var col = ImRaii.PushColor(ImGuiCol.Text, color);
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(entry.Value.TransferredFiles + "/" + entry.Value.TotalFiles);
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(UiSharedService.ByteToString(entry.Value.TransferredBytes) + "/" + UiSharedService.ByteToString(entry.Value.TotalBytes));
                            ImGui.TableNextColumn();
                            col.Dispose();
                            ImGui.TableNextRow();
                        }
                    }

                    ImGui.EndTable();
                }

                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem(Loc.Get("Settings.Transfer.Current.Tab.Blocked") + "###transfersTabBlocked"))
            {
                DrawBlockedTransfers();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawChatConfig()
    {
        _lastTab = "Chat";
        DrawSectionHeader(5);

        if (_moduleRegistry.IsEnabled(ModuleId.Rp))
        {
            UiSharedService.BeginSectionCard(Loc.Get("Settings.RpNamesHeader"), FontAwesomeIcon.IdBadge);

            var useRpNamesOnNameplates = _configService.Current.UseRpNamesOnNameplates;
            if (ToggleSwitch.Draw(Loc.Get("Settings.RpNamesOnNameplates"), ref useRpNamesOnNameplates))
            {
                _configService.Current.UseRpNamesOnNameplates = useRpNamesOnNameplates;
                _configService.Save();
                _guiHookService.RequestRedraw(force: true);
            }

            if (useRpNamesOnNameplates)
            {
                using (ImRaii.PushIndent())
                {
                    var disableInDuty = _configService.Current.DisableNameplatesInDuty;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.DisableInDuty") + "##Nameplates", ref disableInDuty))
                    {
                        _configService.Current.DisableNameplatesInDuty = disableInDuty;
                        _configService.Save();
                    }
                    _uiShared.DrawHelpText(Loc.Get("Settings.DisableInDuty.Help"));
                }
            }

            var useRpNamesInChat = _configService.Current.UseRpNamesInChat;
            if (ToggleSwitch.Draw(Loc.Get("Settings.RpNamesInChat"), ref useRpNamesInChat))
            {
                _configService.Current.UseRpNamesInChat = useRpNamesInChat;
                _configService.Save();
            }

            if (useRpNamesInChat)
            {
                using (ImRaii.PushIndent())
                {
                    var disableInDuty = _configService.Current.DisableRpNamesInChatInDuty;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.DisableInDuty") + "##Chat", ref disableInDuty))
                    {
                        _configService.Current.DisableRpNamesInChatInDuty = disableInDuty;
                        _configService.Save();
                    }
                    _uiShared.DrawHelpText(Loc.Get("Settings.DisableInDuty.Help"));

                    var useChatIconForSelf = _configService.Current.UseChatIconForSelf;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.ChatIcon.Self"), ref useChatIconForSelf))
                    {
                        _configService.Current.UseChatIconForSelf = useChatIconForSelf;
                        _configService.Save();
                    }

                    var useChatIconForOthers = _configService.Current.UseChatIconForOthers;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.ChatIcon.Others"), ref useChatIconForOthers))
                    {
                        _configService.Current.UseChatIconForOthers = useChatIconForOthers;
                        _configService.Save();
                    }

                    if (useChatIconForSelf || useChatIconForOthers)
                    {
                        using (ImRaii.PushIndent())
                        {
                            var disableChatIconInDuty = _configService.Current.DisableChatIconInDuty;
                            if (ToggleSwitch.Draw(Loc.Get("Settings.DisableInDuty") + "##ChatIcon", ref disableChatIconInDuty))
                            {
                                _configService.Current.DisableChatIconInDuty = disableChatIconInDuty;
                                _configService.Save();
                            }
                            _uiShared.DrawHelpText(Loc.Get("Settings.DisableInDuty.Help"));
                        }
                    }
                }
            }

            var useRpNameColors = _configService.Current.UseRpNameColors;
            if (ToggleSwitch.Draw(Loc.Get("Settings.RpNameColors"), ref useRpNameColors))
            {
                _configService.Current.UseRpNameColors = useRpNameColors;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.RpNameColors.Help"));

            if (useRpNameColors)
            {
                using (ImRaii.PushIndent())
                {
                    var disableInDuty = _configService.Current.DisableRpNameColorsInDuty;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.DisableInDuty") + "##Colors", ref disableInDuty))
                    {
                        _configService.Current.DisableRpNameColorsInDuty = disableInDuty;
                        _configService.Save();
                    }
                    _uiShared.DrawHelpText(Loc.Get("Settings.DisableInDuty.Help"));

                    using (ImRaii.Disabled(!_uiShared.ExternalNameColorPluginExists))
                    {
                        var respectExternal = _configService.Current.RespectExternalNameColors;
                        if (ToggleSwitch.Draw(Loc.Get("Settings.RespectExternalNameColors"), ref respectExternal))
                        {
                            _configService.Current.RespectExternalNameColors = respectExternal;
                            _configService.Save();
                        }
                        _uiShared.DrawHelpText(Loc.Get("Settings.RespectExternalNameColors.Help"));
                    }
                }
            }

            UiSharedService.BeginSectionCard(Loc.Get("Settings.EmoteHighlight.Header"), FontAwesomeIcon.Highlighter);

            var emoteHighlightEnabled = _configService.Current.EmoteHighlightEnabled;
            if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.Enable"), ref emoteHighlightEnabled))
            {
                _configService.Current.EmoteHighlightEnabled = emoteHighlightEnabled;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.EmoteHighlight.Enable.Help"));

            if (emoteHighlightEnabled)
            {
                using (ImRaii.PushIndent())
                {
                    var asterisks = _configService.Current.EmoteHighlightAsterisks;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.Asterisks"), ref asterisks))
                    {
                        _configService.Current.EmoteHighlightAsterisks = asterisks;
                        _configService.Save();
                    }

                    var angleBrackets = _configService.Current.EmoteHighlightAngleBrackets;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.AngleBrackets"), ref angleBrackets))
                    {
                        _configService.Current.EmoteHighlightAngleBrackets = angleBrackets;
                        _configService.Save();
                    }

                    var squareBrackets = _configService.Current.EmoteHighlightSquareBrackets;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.SquareBrackets"), ref squareBrackets))
                    {
                        _configService.Current.EmoteHighlightSquareBrackets = squareBrackets;
                        _configService.Save();
                    }

                    var quotes = _configService.Current.EmoteHighlightQuotes;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.Quotes"), ref quotes))
                    {
                        _configService.Current.EmoteHighlightQuotes = quotes;
                        _configService.Save();
                    }
                    _uiShared.DrawHelpText(Loc.Get("Settings.EmoteHighlight.Quotes.Help"));

                    var preserveYellShout = _configService.Current.EmoteHighlightPreserveYellShoutColor;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.PreserveYellShoutColor"), ref preserveYellShout))
                    {
                        _configService.Current.EmoteHighlightPreserveYellShoutColor = preserveYellShout;
                        _configService.Save();
                    }
                    _uiShared.DrawHelpText(Loc.Get("Settings.EmoteHighlight.PreserveYellShoutColor.Help"));

                    if (!preserveYellShout)
                    {
                        using (ImRaii.PushIndent())
                        {
                            var customYellShout = _configService.Current.EmoteHighlightUseCustomYellShoutColor;
                            if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.CustomYellShoutColor"), ref customYellShout))
                            {
                                _configService.Current.EmoteHighlightUseCustomYellShoutColor = customYellShout;
                                _configService.Save();
                            }
                            _uiShared.DrawHelpText(Loc.Get("Settings.EmoteHighlight.CustomYellShoutColor.Help"));

                            if (customYellShout)
                            {
                                DrawColorPaletteRow(
                                    "yellshout",
                                    Loc.Get("Settings.EmoteHighlight.YellShoutColorKey"),
                                    _configService.Current.EmoteHighlightYellShoutColorKey,
                                    ref _yellShoutColorPaletteOpen,
                                    key => { _configService.Current.EmoteHighlightYellShoutColorKey = key; _configService.Save(); });
                            }
                        }
                    }

                    DrawColorPaletteRow(
                        "emote",
                        Loc.Get("Settings.EmoteHighlight.ColorKey"),
                        _configService.Current.EmoteHighlightColorKey,
                        ref _emoteColorPaletteOpen,
                        key => { _configService.Current.EmoteHighlightColorKey = key; _configService.Save(); });

                    ImGui.Spacing();

                    var parentheses = _configService.Current.EmoteHighlightParenthesesGray;
                    if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.Parentheses"), ref parentheses))
                    {
                        _configService.Current.EmoteHighlightParenthesesGray = parentheses;
                        _configService.Save();
                    }
                    _uiShared.DrawHelpText(Loc.Get("Settings.EmoteHighlight.Parentheses.Help"));

                    if (parentheses)
                    {
                        using (ImRaii.PushIndent())
                        {
                            var doubleParentheses = _configService.Current.EmoteHighlightDoubleParentheses;
                            if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.DoubleParentheses"), ref doubleParentheses))
                            {
                                _configService.Current.EmoteHighlightDoubleParentheses = doubleParentheses;
                                _configService.Save();
                            }

                            var chatTwoActive = _uiShared.ChatTwoExists;
                            using (ImRaii.Disabled(chatTwoActive))
                            {
                                var italic = !chatTwoActive && _configService.Current.EmoteHighlightParenthesesItalic;
                                if (ToggleSwitch.Draw(Loc.Get("Settings.EmoteHighlight.Parentheses.Italic"), ref italic))
                                {
                                    _configService.Current.EmoteHighlightParenthesesItalic = italic;
                                    _configService.Save();
                                }
                            }
                            if (chatTwoActive && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                                ImGui.SetTooltip(Loc.Get("Settings.EmoteHighlight.Parentheses.Italic.ChatTwoWarning"));

                            DrawColorPaletteRow(
                                "hrp",
                                Loc.Get("Settings.EmoteHighlight.HrpColorKey"),
                                _configService.Current.EmoteHighlightParenthesesColorKey,
                                ref _hrpColorPaletteOpen,
                                key => { _configService.Current.EmoteHighlightParenthesesColorKey = key; _configService.Save(); });
                        }
                    }
                }
            }
        }
        

        if (!_moduleRegistry.IsEnabled(ModuleId.ChatPlus)) return;

        DrawTargetingIndicatorSettings();

        DrawChatTargetSoundSettings();

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Typing.BubbleHeader"), FontAwesomeIcon.CommentDots);
        DrawTypingSettings();
    }

    private void DrawTargetingIndicatorSettings()
    {
        UiSharedService.BeginSectionCard(Loc.Get("Settings.TargetingIndicator.Header"), FontAwesomeIcon.Eye);

        var enabled = _configService.Current.TargetingIndicatorEnabled;
        if (ToggleSwitch.Draw(Loc.Get("Settings.TargetingIndicator.Enable"), ref enabled))
        {
            _configService.Current.TargetingIndicatorEnabled = enabled;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.TargetingIndicator.Enable.Help"));

        if (!enabled)
            return;

        using (ImRaii.PushIndent())
        {
            var style = _configService.Current.TargetingIndicatorStyle;
            ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
            TargetingIndicatorStyle? selectedStyle = _uiShared.DrawCombo($"{Loc.Get("Settings.TargetingIndicator.Style")}##targetingIndicatorStyle",
                Enum.GetValues<TargetingIndicatorStyle>(),
                value => value == TargetingIndicatorStyle.Eye
                    ? Loc.Get("Settings.TargetingIndicator.Style.Eye")
                    : Loc.Get("Settings.TargetingIndicator.Style.Eyes"),
                null,
                style);
            if (selectedStyle.HasValue && selectedStyle.Value != style)
            {
                _configService.Current.TargetingIndicatorStyle = selectedStyle.Value;
                _configService.Save();
            }

            var size = _configService.Current.TargetingIndicatorSize;
            ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
            if (ThemedSlider.Int(Loc.Get("Settings.TargetingIndicator.Size"), ref size, TargetingIndicatorOverlay.MinSize, TargetingIndicatorOverlay.MaxSize))
            {
                _configService.Current.TargetingIndicatorSize = size;
                _configService.Save();
            }

            var height = _configService.Current.TargetingIndicatorHeight;
            ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
            if (ThemedSlider.Int(Loc.Get("Settings.TargetingIndicator.Height"), ref height, 0, TargetingIndicatorOverlay.MaxHeight))
            {
                _configService.Current.TargetingIndicatorHeight = height;
                _configService.Save();
            }

            var previewing = TargetingIndicatorOverlay.IsPreviewing;
            var previewClicked = CapsuleButton.DrawInline(
                Loc.Get(previewing ? "Settings.TargetingIndicator.HidePreview" : "Settings.TargetingIndicator.Preview") + "##targetingIndicatorPreview",
                previewing ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye);
            UiSharedService.AttachToolTip(Loc.Get("Settings.TargetingIndicator.Preview.Help"));
            if (previewing != previewClicked)
                TargetingIndicatorOverlay.KeepPreview();
            else if (previewing)
                TargetingIndicatorOverlay.StopPreview();
        }
    }

    private void DrawChatTargetSoundSettings()
    {
        UiSharedService.BeginSectionCard(Loc.Get("Settings.ChatTargetSound.Header"), FontAwesomeIcon.VolumeUp);

        var masterEnabled = _configService.Current.ChatTargetSoundMasterEnabled;
        if (ToggleSwitch.Draw(Loc.Get("Settings.ChatTargetSound.MasterEnable"), ref masterEnabled))
        {
            _configService.Current.ChatTargetSoundMasterEnabled = masterEnabled;
            _configService.Save();
        }

        if (!masterEnabled)
            return;

        using (ImRaii.PushIndent())
        {
            var reverse = _configService.Current.ChatTargetSoundReverseEnabled;
            if (ToggleSwitch.Draw(Loc.Get("Settings.ChatTargetSound.Reverse"), ref reverse))
            {
                _configService.Current.ChatTargetSoundReverseEnabled = reverse;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.ChatTargetSound.Reverse.Help"));

            var enabled = _configService.Current.ChatTargetSoundEnabled;
            if (ToggleSwitch.Draw(Loc.Get("Settings.ChatTargetSound.Enable"), ref enabled))
            {
                _configService.Current.ChatTargetSoundEnabled = enabled;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.ChatTargetSound.Enable.Help"));

            ImGuiHelpers.ScaledDummy(3f);

            var soundIndex = _configService.Current.ChatTargetSoundIndex;
            ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
            var preview = string.Format(Loc.Get("Settings.ChatTargetSound.SoundItem"), soundIndex);
            using (var combo = UiSharedService.Combo(Loc.Get("Settings.ChatTargetSound.SoundIndex"), preview))
            {
                if (combo)
                {
                    for (var i = 1; i <= 16; i++)
                    {
                        var isSelected = soundIndex == i;
                        if (ImGui.Selectable(string.Format(Loc.Get("Settings.ChatTargetSound.SoundItem"), i), isSelected))
                        {
                            _configService.Current.ChatTargetSoundIndex = i;
                            _configService.Save();
                            FFXIVClientStructs.FFXIV.Client.UI.UIGlobals.PlayChatSoundEffect((uint)i);
                        }
                        if (isSelected)
                            ImGui.SetItemDefaultFocus();
                    }
                }
            }

            ImGuiHelpers.ScaledDummy(5f);

            DrawTargetSoundPairOverrides();

            ImGuiHelpers.ScaledDummy(5f);

            DrawTargetSoundGroupOverrides();
        }
    }

    /// <summary>
    /// Dessine la section de surcharges de son par pair dans les settings.
    /// </summary>
    private void DrawTargetSoundPairOverrides()
    {
        var pairEnabled = _configService.Current.ChatTargetSoundPairOverridesEnabled;
        if (ToggleSwitch.Draw(Loc.Get("Settings.ChatTargetSound.Override.EnablePair"), ref pairEnabled))
        {
            _configService.Current.ChatTargetSoundPairOverridesEnabled = pairEnabled;
            _configService.Save();
        }

        if (!pairEnabled)
            return;

        using var indent = ImRaii.PushIndent(20f);

        var overrides = _configService.Current.PairTargetSoundOverrides;
        var allPairs = _pairManager.DirectPairs;
        string? toRemove = null;

        // Afficher les surcharges existantes
        foreach (var (uid, soundValue) in overrides)
        {
            using var id = ImRaii.PushId("pair_ov_" + uid);

            // Trouver le nom affiché du pair
            var pair = allPairs.FirstOrDefault(p => string.Equals(p.UserData.UID, uid, StringComparison.Ordinal));
            var noteOrName = pair?.GetNoteOrName();
            var displayName = noteOrName != null
                ? $"{noteOrName} ({pair!.UserData.AliasOrUID})"
                : pair?.UserData.AliasOrUID ?? _serverConfigurationManager.GetNoteForUid(uid) ?? uid;

            // Combo de sélection du son
            var currentSound = soundValue;
            var soundPreview = currentSound == 0
                ? Loc.Get("Settings.ChatTargetSound.Override.Disabled")
                : string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.ChatTargetSound.SoundItem"), currentSound);

            ImGui.SetNextItemWidth(150 * ImGuiHelpers.GlobalScale);
            using (var combo = UiSharedService.Combo("##sound", soundPreview))
            {
                if (combo)
                {
                    if (ImGui.Selectable(Loc.Get("Settings.ChatTargetSound.Override.Disabled"), currentSound == 0))
                    {
                        overrides[uid] = 0;
                        _configService.Save();
                    }
                    for (var i = 1; i <= 16; i++)
                    {
                        if (ImGui.Selectable(string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.ChatTargetSound.SoundItem"), i), currentSound == i))
                        {
                            overrides[uid] = i;
                            _configService.Save();
                            FFXIVClientStructs.FFXIV.Client.UI.UIGlobals.PlayChatSoundEffect((uint)i);
                        }
                    }
                }
            }

            ImGui.SameLine();
            ImGui.TextUnformatted(displayName);

            ImGui.SameLine();
            if (_uiShared.IconButton(FontAwesomeIcon.Trash))
            {
                toRemove = uid;
            }
        }

        if (toRemove != null)
        {
            overrides.Remove(toRemove);
            _configService.Save();
        }

        // Combo recherchable pour ajouter un nouveau pair
        var availablePairs = allPairs
            .Where(p => !overrides.ContainsKey(p.UserData.UID))
            .OrderBy(p => p.GetNoteOrName() ?? p.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (availablePairs.Count > 0)
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            using var combo = UiSharedService.Combo("##add_pair_override", Loc.Get("Settings.ChatTargetSound.Override.SelectPair"));
            if (combo)
            {
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##pair_search", Loc.Get("Settings.ChatTargetSound.Override.SearchHint"), ref _targetSoundPairSearch, 128);
                ImGui.Separator();

                var search = _targetSoundPairSearch.Trim();
                foreach (var pair in availablePairs)
                {
                    var noteOrName = pair.GetNoteOrName();
                    var label = noteOrName != null
                        ? $"{noteOrName} ({pair.UserData.AliasOrUID})"
                        : pair.UserData.AliasOrUID;

                    // Filtrer par recherche
                    if (!string.IsNullOrEmpty(search)
                        && !label.Contains(search, StringComparison.OrdinalIgnoreCase)
                        && !pair.UserData.UID.Contains(search, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (ImGui.Selectable(label))
                    {
                        overrides[pair.UserData.UID] = _configService.Current.ChatTargetSoundIndex;
                        _configService.Save();
                        _targetSoundPairSearch = string.Empty;
                    }
                }
            }
            else
            {
                // Réinitialiser la recherche quand le combo se ferme
                _targetSoundPairSearch = string.Empty;
            }
        }
    }

    /// <summary>
    /// Dessine la section de surcharges de son par syncshell dans les settings.
    /// </summary>
    private void DrawTargetSoundGroupOverrides()
    {
        var groupEnabled = _configService.Current.ChatTargetSoundGroupOverridesEnabled;
        if (ToggleSwitch.Draw(Loc.Get("Settings.ChatTargetSound.Override.EnableGroup"), ref groupEnabled))
        {
            _configService.Current.ChatTargetSoundGroupOverridesEnabled = groupEnabled;
            _configService.Save();
        }

        if (!groupEnabled)
            return;

        using var indent = ImRaii.PushIndent(20f);

        var overrides = _configService.Current.GroupTargetSoundOverrides;
        var allGroups = _pairManager.GroupPairs.Keys.ToList();
        string? toRemove = null;

        // Afficher les surcharges existantes
        foreach (var (gid, soundValue) in overrides)
        {
            using var id = ImRaii.PushId("group_ov_" + gid);

            // Trouver le nom du syncshell
            var group = allGroups.FirstOrDefault(g => string.Equals(g.Group.GID, gid, StringComparison.Ordinal));
            var displayName = group?.Group.AliasOrGID ?? _serverConfigurationManager.GetNoteForGid(gid) ?? gid;

            // Combo de sélection du son
            var currentSound = soundValue;
            var soundPreview = currentSound == 0
                ? Loc.Get("Settings.ChatTargetSound.Override.Disabled")
                : string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.ChatTargetSound.SoundItem"), currentSound);

            ImGui.SetNextItemWidth(150 * ImGuiHelpers.GlobalScale);
            using (var combo = UiSharedService.Combo("##sound", soundPreview))
            {
                if (combo)
                {
                    if (ImGui.Selectable(Loc.Get("Settings.ChatTargetSound.Override.Disabled"), currentSound == 0))
                    {
                        overrides[gid] = 0;
                        _configService.Save();
                    }
                    for (var i = 1; i <= 16; i++)
                    {
                        if (ImGui.Selectable(string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.ChatTargetSound.SoundItem"), i), currentSound == i))
                        {
                            overrides[gid] = i;
                            _configService.Save();
                            FFXIVClientStructs.FFXIV.Client.UI.UIGlobals.PlayChatSoundEffect((uint)i);
                        }
                    }
                }
            }

            ImGui.SameLine();
            ImGui.TextUnformatted(displayName);

            ImGui.SameLine();
            if (_uiShared.IconButton(FontAwesomeIcon.Trash))
            {
                toRemove = gid;
            }
        }

        if (toRemove != null)
        {
            overrides.Remove(toRemove);
            _configService.Save();
        }

        // Combo recherchable pour ajouter un nouveau syncshell
        var availableGroups = allGroups
            .Where(g => !overrides.ContainsKey(g.Group.GID))
            .OrderBy(g => g.Group.AliasOrGID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (availableGroups.Count > 0)
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            using var combo = UiSharedService.Combo("##add_group_override", Loc.Get("Settings.ChatTargetSound.Override.SelectGroup"));
            if (combo)
            {
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##group_search", Loc.Get("Settings.ChatTargetSound.Override.SearchHint"), ref _targetSoundGroupSearch, 128);
                ImGui.Separator();

                var search = _targetSoundGroupSearch.Trim();
                foreach (var group in availableGroups)
                {
                    var label = group.Group.AliasOrGID;
                    var note = _serverConfigurationManager.GetNoteForGid(group.Group.GID);
                    var displayLabel = note != null ? $"{note} ({label})" : label;

                    // Filtrer par recherche
                    if (!string.IsNullOrEmpty(search)
                        && !displayLabel.Contains(search, StringComparison.OrdinalIgnoreCase)
                        && !group.Group.GID.Contains(search, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (ImGui.Selectable(displayLabel))
                    {
                        overrides[group.Group.GID] = _configService.Current.ChatTargetSoundIndex;
                        _configService.Save();
                        _targetSoundGroupSearch = string.Empty;
                    }
                }
            }
            else
            {
                _targetSoundGroupSearch = string.Empty;
            }
        }
    }

    private void DrawColorPaletteRow(string id, string label, ushort currentKey, ref bool paletteOpen, Action<ushort> onSelect)
    {
        var uiColors = _dalamudUtilService.UiColors.Value;
        var previewSize = new Vector2(20 * ImGuiHelpers.GlobalScale, 20 * ImGuiHelpers.GlobalScale);

        var currentColor = uiColors.TryGetValue(currentKey, out var currentUiColor)
            ? UiColorToVector4(currentUiColor.Dark)
            : new Vector4(1.0f, 1.0f, 1.0f, 1.0f);

        using (ImRaii.PushColor(ImGuiCol.Button, currentColor))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, currentColor))
        using (ImRaii.PushColor(ImGuiCol.ButtonActive, currentColor))
        {
            ImGui.Button($"##{id}_preview", previewSize);
        }

        ImGui.SameLine();
        var arrow = paletteOpen ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(arrow.ToIconString() + $"##{id}_toggle"))
                paletteOpen = !paletteOpen;
        }

        ImGui.SameLine();
        ImGui.TextUnformatted(label);

        if (!paletteOpen)
            return;

        var buttonSize = new Vector2(20 * ImGuiHelpers.GlobalScale, 20 * ImGuiHelpers.GlobalScale);
        var spacing = 2 * ImGuiHelpers.GlobalScale;
        var contentWidth = ImGui.GetContentRegionAvail().X;
        var buttonsPerRow = Math.Max(1, (int)((contentWidth + spacing) / (buttonSize.X + spacing)));

        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(spacing, spacing)))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 2.0f))
        {
            var col = 0;
            foreach (var (rowId, uiColor) in uiColors.OrderBy(kv => kv.Key))
            {
                var rgba = uiColor.Dark;
                if ((rgba & 0xFFFFFF00) == 0)
                    continue;

                var color = UiColorToVector4(rgba);
                var isSelected = currentKey == (ushort)rowId;

                using (ImRaii.PushColor(ImGuiCol.Button, color))
                using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(Math.Min(color.X * 1.2f, 1.0f), Math.Min(color.Y * 1.2f, 1.0f), Math.Min(color.Z * 1.2f, 1.0f), 1.0f)))
                using (ImRaii.PushColor(ImGuiCol.ButtonActive, new Vector4(color.X * 0.8f, color.Y * 0.8f, color.Z * 0.8f, 1.0f)))
                using (ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, isSelected ? 2.0f : 0.0f))
                using (ImRaii.PushColor(ImGuiCol.Border, new Vector4(1.0f, 1.0f, 1.0f, 1.0f)))
                {
                    if (ImGui.Button($"##{id}_color_{rowId}", buttonSize))
                        onSelect((ushort)rowId);
                }

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"#{rowId}");

                col++;
                if (col < buttonsPerRow)
                    ImGui.SameLine();
                else
                    col = 0;
            }
            if (col != 0)
                ImGui.NewLine();
        }
    }

    private static Vector4 UiColorToVector4(uint rgba)
    {
        var r = ((rgba >> 24) & 0xFF) / 255.0f;
        var g = ((rgba >> 16) & 0xFF) / 255.0f;
        var b = ((rgba >> 8) & 0xFF) / 255.0f;
        var a = (rgba & 0xFF) / 255.0f;
        return new Vector4(r, g, b, a);
    }

    private static void DrawPrivacyDescription(float availWidth)
    {
        var description = Loc.Get("Settings.Section.Privacy.Desc");
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
        {
            var descSz = ImGui.CalcTextSize(description);
            if (descSz.X <= availWidth)
            {
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - descSz.X) / 2f);
                ImGui.TextUnformatted(description);
            }
            else
            {
                float margin = availWidth * 0.05f;
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + margin);
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + availWidth - margin * 2f);
                ImGui.TextWrapped(description);
                ImGui.PopTextWrapPos();
            }
        }
    }

    private static void DrawPrivacyOptionState(string key, bool enabled)
    {
        ImGui.Bullet();
        ImGui.SameLine();
        ImGui.TextUnformatted(Loc.Get(key));
        ImGui.SameLine();
        UiSharedService.ColorText(Loc.Get(enabled ? "Settings.Privacy.Optional.On" : "Settings.Privacy.Optional.Off"),
            enabled ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey3);
    }

    private void DrawPrivacy()
    {
        _lastTab = "Privacy";

        // EU Pantone blue #003399
        // Custom section header
        ImGuiHelpers.ScaledDummy(6f);
        var availWidth = ImGui.GetContentRegionAvail().X;
        string iconStr = FontAwesomeIcon.ShieldAlt.ToIconString();
        using (_uiShared.IconFont.Push())
        {
            var iconSz = ImGui.CalcTextSize(iconStr);
            float scale = 1.6f;
            var scaledSz = iconSz * scale;
            var pos = ImGui.GetCursorScreenPos();
            float iconX = pos.X + (availWidth - scaledSz.X) / 2f;
            ImGui.Dummy(new Vector2(0, scaledSz.Y));
            ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), ImGui.GetFontSize() * scale, new Vector2(iconX, pos.Y), ImGui.GetColorU32(UiSharedService.AccentColor), iconStr);
        }
        ImGuiHelpers.ScaledDummy(4f);
        using (_uiShared.UidFont.Push())
        {
            var titleSz = ImGui.CalcTextSize(Loc.Get("Settings.Privacy.Title"));
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - titleSz.X) / 2f);
            UiSharedService.ColorText(Loc.Get("Settings.Privacy.Title"), UiSharedService.AccentColor);
        }
        ImGuiHelpers.ScaledDummy(2f);
        DrawPrivacyDescription(availWidth);
        ImGuiHelpers.ScaledDummy(6f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(4f);

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Privacy.ConsentStatus"), FontAwesomeIcon.UserCheck);

        if (_rgpdDataService.IsRgpdConsentValid)
        {
            UiSharedService.ColorText(Loc.Get("Settings.Privacy.ConsentActive"), ImGuiColors.HealerGreen);
            if (_configService.Current.RgpdConsentDate.HasValue)
            {
                ImGui.SameLine();
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
                    ImGui.TextUnformatted($"({_configService.Current.RgpdConsentDate.Value:dd/MM/yyyy})");
            }
            ImGuiHelpers.ScaledDummy(2f);

            ImGui.Bullet();
            ImGui.SameLine();
            ImGui.TextUnformatted(Loc.Get("Settings.Privacy.ConsentDetail.Mandatory"));

            ImGuiHelpers.ScaledDummy(4f);
            UiSharedService.TextWrapped(Loc.Get("Settings.Privacy.Optional.Intro"));
            ImGuiHelpers.ScaledDummy(2f);
            var choices = _rgpdDataService.CurrentOptionalChoices;
            DrawPrivacyOptionState("Rgpd.Consent.Optional.Nearby", choices.NearbyDiscovery);
            DrawPrivacyOptionState("Rgpd.Consent.Optional.Position", choices.ProximityPosition);
            DrawPrivacyOptionState("Rgpd.Consent.Optional.Typing", choices.TypingIndicator);
            DrawPrivacyOptionState("Rgpd.Consent.Optional.Plugins", choices.PluginSharing);
        }
        else
        {
            UiSharedService.ColorText(Loc.Get("Settings.Privacy.ConsentExpired"), ImGuiColors.DalamudYellow);
        }

        ImGuiHelpers.ScaledDummy(4f);
        UiSharedService.ColorTextWrapped(Loc.Get("Rgpd.Consent.Reassurance"), ImGuiColors.HealerGreen);

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Privacy.Export.Header"), FontAwesomeIcon.FileExport);
        UiSharedService.TextWrapped(Loc.Get("Settings.Privacy.Export.Description"));
        ImGuiHelpers.ScaledDummy(4f);

        if (_uiShared.IconTextButton(FontAwesomeIcon.FileExport, Loc.Get("Settings.Privacy.Export.LocalButton")))
        {
            Mediator.Publish(new RgpdDataExportRequestMessage());
            _rgpdExportStatusMessage = Loc.Get("Settings.Privacy.Export.InProgress");
        }

        if (_apiController.ServerAlive)
        {
            ImGui.SameLine();
            if (_uiShared.IconTextButton(FontAwesomeIcon.CloudDownloadAlt, Loc.Get("Settings.Privacy.Export.ServerButton")))
            {
                _rgpdExportStatusMessage = Loc.Get("Settings.Privacy.Export.InProgress");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var result = await _apiController.UserRgpdExportData().ConfigureAwait(false);
                        if (result == null)
                        {
                            _rgpdExportStatusMessage = Loc.Get("Settings.Privacy.Export.Failed");
                            return;
                        }

                        var exportDir = !string.IsNullOrEmpty(_configService.Current.ExportFolder)
                            ? _configService.Current.ExportFolder
                            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                        Directory.CreateDirectory(exportDir);
                        var path = Path.Combine(exportDir, $"umbrasync_server_export_{DateTime.UtcNow:yyyyMMdd_HHmmss}.json");
                        var json = System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                        await File.WriteAllTextAsync(path, json).ConfigureAwait(false);
                        _rgpdExportStatusMessage = string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.Privacy.Export.Success"), path);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "RGPD server export failed");
                        _rgpdExportStatusMessage = Loc.Get("Settings.Privacy.Export.Failed");
                    }
                });
            }
        }

        if (!string.IsNullOrEmpty(_rgpdExportStatusMessage))
        {
            ImGuiHelpers.ScaledDummy(2f);
            UiSharedService.TextWrapped(_rgpdExportStatusMessage);
        }

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Privacy.Delete.Header"), FontAwesomeIcon.Trash);
        UiSharedService.TextWrapped(Loc.Get("Settings.Privacy.Delete.Description"));
        ImGuiHelpers.ScaledDummy(4f);

        if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, Loc.Get("Settings.Privacy.Delete.LocalButton")))
        {
            _rgpdDeleteConfirmShown = true;
            ImGui.OpenPopup("###rgpdDeleteLocalPopup");
        }

        if (ImGui.BeginPopupModal(Loc.Get("Settings.Privacy.Delete.ConfirmTitle") + "###rgpdDeleteLocalPopup", ref _rgpdDeleteConfirmShown, UiSharedService.PopupWindowFlags))
        {
            UiSharedService.TextWrapped(Loc.Get("Settings.Privacy.Delete.ConfirmMessage"));
            ImGui.Separator();
            ImGui.Spacing();
            var buttonSize = (ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X - ImGui.GetStyle().ItemSpacing.X) / 2;

            if (ImGui.Button(Loc.Get("Settings.Privacy.Delete.ConfirmYes"), new Vector2(buttonSize, 0)))
            {
                _rgpdDeleteStatusMessage = Loc.Get("Settings.Privacy.Delete.InProgress");
                Mediator.Publish(new RgpdLocalDataDeletionRequestMessage());
                _rgpdDeleteConfirmShown = false;
            }
            ImGui.SameLine();
            if (ImGui.Button(Loc.Get("Common.Cancel") + "##cancelRgpdDelete", new Vector2(buttonSize, 0)))
                _rgpdDeleteConfirmShown = false;

            UiSharedService.SetScaledWindowSize(350);
            ImGui.EndPopup();
        }

        if (!string.IsNullOrEmpty(_rgpdDeleteStatusMessage))
        {
            ImGuiHelpers.ScaledDummy(2f);
            UiSharedService.TextWrapped(_rgpdDeleteStatusMessage);
        }

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Privacy.ServerDelete.Header"), FontAwesomeIcon.Eraser);
        UiSharedService.TextWrapped(Loc.Get("Settings.Privacy.ServerDelete.Description"));
        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.ColorTextWrapped(Loc.Get("Rgpd.Consent.ConnectNotice"), ImGuiColors.DalamudGrey3);
        ImGuiHelpers.ScaledDummy(4f);

        using (ImRaii.Disabled(!_apiController.ServerAlive))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.UserSlash, Loc.Get("Settings.Privacy.ServerDelete.Button")))
            {
                _rgpdServerDeleteTypedConfirmation = string.Empty;
                _rgpdServerDeleteConfirmShown = true;
                ImGui.OpenPopup("###rgpdDeleteServerPopup");
            }
        }
        if (!_apiController.ServerAlive)
        {
            ImGuiHelpers.ScaledDummy(2f);
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.Privacy.ServerDelete.Offline"), ImGuiColors.DalamudYellow);
        }

        if (ImGui.BeginPopupModal(Loc.Get("Settings.Privacy.ServerDelete.ConfirmTitle") + "###rgpdDeleteServerPopup", ref _rgpdServerDeleteConfirmShown, UiSharedService.PopupWindowFlags))
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.Privacy.ServerDelete.ConfirmMessage"), ImGuiColors.DalamudRed);
            ImGuiHelpers.ScaledDummy(4f);

            var expectedWord = Loc.Get("Settings.Privacy.ServerDelete.ConfirmWord");
            UiSharedService.TextWrapped(string.Format(CultureInfo.InvariantCulture, Loc.Get("Settings.Privacy.ServerDelete.ConfirmPrompt"), expectedWord));
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            ImGui.InputText("##rgpdServerDeleteConfirm", ref _rgpdServerDeleteTypedConfirmation, 32);

            ImGui.Separator();
            ImGui.Spacing();
            var serverButtonSize = (ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X - ImGui.GetStyle().ItemSpacing.X) / 2;

            using (ImRaii.Disabled(!string.Equals(_rgpdServerDeleteTypedConfirmation.Trim(), expectedWord, StringComparison.OrdinalIgnoreCase)))
            {
                if (ImGui.Button(Loc.Get("Settings.Privacy.ServerDelete.ConfirmYes"), new Vector2(serverButtonSize, 0)))
                {
                    _rgpdServerDeleteConfirmShown = false;
                    _rgpdServerDeleteTypedConfirmation = string.Empty;
                    _rgpdDeleteStatusMessage = Loc.Get("Settings.Privacy.ServerDelete.InProgress");
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _apiController.UserRgpdDeleteAllData().ConfigureAwait(false);
                            _rgpdDeleteStatusMessage = Loc.Get("Settings.Privacy.ServerDelete.Done");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "RGPD server-side erasure failed");
                            _rgpdDeleteStatusMessage = Loc.Get("Settings.Privacy.ServerDelete.Failed");
                        }
                    });
                }
            }
            ImGui.SameLine();
            if (ImGui.Button(Loc.Get("Common.Cancel") + "##cancelRgpdServerDelete", new Vector2(serverButtonSize, 0)))
                _rgpdServerDeleteConfirmShown = false;

            UiSharedService.SetScaledWindowSize(400);
            ImGui.EndPopup();
        }

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Privacy.Revoke.Header"), FontAwesomeIcon.Ban);
        UiSharedService.TextWrapped(Loc.Get("Settings.Privacy.Revoke.Description"));
        ImGuiHelpers.ScaledDummy(4f);

        if (_uiShared.IconTextButton(FontAwesomeIcon.Ban, Loc.Get("Settings.Privacy.Revoke.Button")))
        {
            _rgpdRevokeConfirmShown = true;
            ImGui.OpenPopup("###rgpdRevokePopup");
        }

        if (ImGui.BeginPopupModal(Loc.Get("Settings.Privacy.Revoke.ConfirmTitle") + "###rgpdRevokePopup", ref _rgpdRevokeConfirmShown, UiSharedService.PopupWindowFlags))
        {
            UiSharedService.TextWrapped(Loc.Get("Settings.Privacy.Revoke.ConfirmMessage"));
            ImGui.Separator();
            ImGui.Spacing();
            var buttonSize = (ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X - ImGui.GetStyle().ItemSpacing.X) / 2;

            if (ImGui.Button(Loc.Get("Settings.Privacy.Revoke.ConfirmYes"), new Vector2(buttonSize, 0)))
            {
                _rgpdDataService.RevokeRgpdConsent();
                _rgpdRevokeConfirmShown = false;
                Mediator.Publish(new SwitchToIntroUiMessage());
            }
            ImGui.SameLine();
            if (ImGui.Button(Loc.Get("Common.Cancel") + "##cancelRgpdRevoke", new Vector2(buttonSize, 0)))
                _rgpdRevokeConfirmShown = false;

            UiSharedService.SetScaledWindowSize(350);
            ImGui.EndPopup();
        }

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Privacy.Rights.Header"), FontAwesomeIcon.BalanceScale);

        string[] rightKeys = [
            "Settings.Privacy.Rights.Access",
            "Settings.Privacy.Rights.Rectification",
            "Settings.Privacy.Rights.Erasure",
            "Settings.Privacy.Rights.Portability",
            "Settings.Privacy.Rights.Opposition",
            "Settings.Privacy.Rights.Limitation",
        ];
        foreach (var key in rightKeys)
        {
            ImGui.Bullet();
            ImGui.SameLine();
            UiSharedService.TextWrapped(Loc.Get(key));
        }
    }

    private void DrawAdvanced()
    {
        _lastTab = "Advanced";
        DrawSectionHeader(9);

        // --- Plugin Compatibility ---
        UiSharedService.DrawSectionCard(Loc.Get("Settings.Advanced.PluginCompatibility"), FontAwesomeIcon.PuzzlePiece, () =>
        {
            _ = _uiShared.DrawOtherPluginState();
        });

        // --- Settings ---
        UiSharedService.DrawSectionCard(Loc.Get("Settings.Advanced.Options.Title"), FontAwesomeIcon.Wrench, () =>
        {
            // Umbra API
            bool umbraApi = _configService.Current.UmbraAPI;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.UmbraApi"), ref umbraApi))
            {
                _configService.Current.UmbraAPI = umbraApi;
                _configService.Save();
                _ipcProvider.HandleMareImpersonation();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.UmbraApi.Help"));
            ImGui.SameLine();
            if (_ipcProvider.ImpersonationActive)
                UiSharedService.ColorTextWrapped(Loc.Get("Settings.Advanced.UmbraApi.Active"), UiSharedService.AccentColor);
            else if (!umbraApi)
                UiSharedService.ColorTextWrapped(Loc.Get("Settings.Advanced.UmbraApi.Disabled"), ImGuiColors.DalamudYellow);
            else if (_ipcProvider.MarePluginEnabled)
                UiSharedService.ColorTextWrapped(Loc.Get("Settings.Advanced.UmbraApi.OtherProvider"), ImGuiColors.DalamudYellow);
            else
                UiSharedService.ColorTextWrapped(Loc.Get("Settings.Advanced.UmbraApi.Unknown"), UiSharedService.AccentColor);

            ImGuiHelpers.ScaledDummy(2f);

            // Log Events
            bool logEvents = _configService.Current.LogEvents;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.LogEvents"), ref logEvents))
            {
                _configService.Current.LogEvents = logEvents;
                _configService.Save();
            }
            ImGui.SameLine();
            if (_uiShared.IconTextButton(FontAwesomeIcon.NotesMedical, Loc.Get("Settings.Advanced.OpenEventViewer")))
            {
                Mediator.Publish(new UiToggleMessage(typeof(EventViewerUI)));
            }

            ImGuiHelpers.ScaledDummy(2f);

            // Hold combat
            bool holdCombatApplication = _configService.Current.HoldCombatApplication;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.HoldCombat"), ref holdCombatApplication))
            {
                if (!holdCombatApplication)
                    Mediator.Publish(new CombatOrPerformanceEndMessage());
                _configService.Current.HoldCombatApplication = holdCombatApplication;
                _configService.Save();
            }

            ImGuiHelpers.ScaledDummy(2f);

            // Serialized applications
            bool serializedApplications = _configService.Current.SerialApplication;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.SerialApply"), ref serializedApplications))
            {
                _configService.Current.SerialApplication = serializedApplications;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.SerialApply.Help"));
            if (_uiShared.IsDevBuild)
            {
                ImGuiHelpers.ScaledDummy(4f);
                ImGui.Separator();
                ImGuiHelpers.ScaledDummy(2f);
                UiSharedService.DrawCardTitle(FontAwesomeIcon.Server, Loc.Get("Settings.Advanced.DevServer.Title"));
                UiSharedService.ColorTextWrapped(Loc.Get("Settings.Advanced.DevServer.Warning"), ImGuiColors.DalamudYellow);
                ImGuiHelpers.ScaledDummy(2f);
                _ = _uiShared.DrawServiceSelection(selectOnChange: false, intro: false);
            }
        });

        // --- Character Data Settings ---
        UiSharedService.DrawSectionCard(Loc.Get("Settings.Advanced.CharaData"), FontAwesomeIcon.UserEdit, () =>
        {
            bool openInGpose = _charaDataConfigService.Current.OpenMareHubOnGposeStart;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.CharaData.OpenGpose"), ref openInGpose))
            {
                _charaDataConfigService.Current.OpenMareHubOnGposeStart = openInGpose;
                _charaDataConfigService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.CharaData.OpenGpose.Help"));

            ImGuiHelpers.ScaledDummy(2f);

            bool downloadDataOnConnection = _charaDataConfigService.Current.DownloadMcdDataOnConnection;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.CharaData.DownloadOnConnect"), ref downloadDataOnConnection))
            {
                _charaDataConfigService.Current.DownloadMcdDataOnConnection = downloadDataOnConnection;
                _charaDataConfigService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.CharaData.DownloadOnConnect.Help"));

            bool autoFetchMcdfOnConnect = _configService.Current.AutoFetchMcdfOnConnect;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Transfer.AutoFetchMcdfOnConnect"), ref autoFetchMcdfOnConnect))
            {
                _configService.Current.AutoFetchMcdfOnConnect = autoFetchMcdfOnConnect;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.AutoFetchMcdfOnConnect.Help"));

            bool encryptMcdfShares = _configService.Current.EncryptMcdfShares;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Transfer.EncryptMcdfShares"), ref encryptMcdfShares))
            {
                _configService.Current.EncryptMcdfShares = encryptMcdfShares;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.EncryptMcdfShares.Help"));
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.Transfer.EncryptMcdfShares.Summary"), ImGuiColors.DalamudGrey);
            if (encryptMcdfShares) UiSharedService.ColorTextWrapped(Loc.Get("Settings.Transfer.EncryptMcdfShares.KeepKey"), ImGuiColors.DalamudYellow);

            int trustedSyncshells = _shareKeyring.CountTrustedSyncshells();
            if (trustedSyncshells > 0)
            {
                if (_uiShared.IconTextButton(FontAwesomeIcon.UserLock, string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.Transfer.EncryptMcdfShares.ClearTrusted"), trustedSyncshells)))
                    _shareKeyring.ClearTrustedSyncshells();
                UiSharedService.AttachToolTip(Loc.Get("Settings.Transfer.EncryptMcdfShares.ClearTrusted.Help"));
            }

            ImGuiHelpers.ScaledDummy(2f);

            bool showHelpTexts = _charaDataConfigService.Current.ShowHelpTexts;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.CharaData.ShowHelp"), ref showHelpTexts))
            {
                _charaDataConfigService.Current.ShowHelpTexts = showHelpTexts;
                _charaDataConfigService.Save();
            }

            ImGuiHelpers.ScaledDummy(2f);

            bool abbreviateNames = _charaDataConfigService.Current.AbbreviateCharaNames;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.CharaData.AbbreviateNames"), ref abbreviateNames))
            {
                _charaDataConfigService.Current.AbbreviateCharaNames = abbreviateNames;
                _charaDataConfigService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.CharaData.AbbreviateNames.Help"));

            ImGuiHelpers.ScaledDummy(2f);

            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(Loc.Get("Settings.Advanced.CharaData.LastExportFolder"));
            ImGui.SameLine(300);
            ImGui.AlignTextToFramePadding();
            var exportFolder = _charaDataConfigService.Current.LastSavedCharaDataLocation;
            ImGui.TextUnformatted(string.IsNullOrEmpty(exportFolder) ? Loc.Get("Settings.Advanced.CharaData.NotSet") : exportFolder);
            if (_uiShared.IconTextButton(FontAwesomeIcon.Ban, Loc.Get("Settings.Advanced.CharaData.ClearExportFolder")))
            {
                _charaDataConfigService.Current.LastSavedCharaDataLocation = string.Empty;
                _charaDataConfigService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.CharaData.ClearExportFolder.Help"));
        });

        // --- Debug ---
        // --- Expérimental ---
        UiSharedService.DrawSectionCard(Loc.Get("Settings.Advanced.Experimental.Title"), FontAwesomeIcon.Flask, () =>
        {
            bool enableSoftRedraw = _configService.Current.EnableSoftRedraw;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.Experimental.SoftRedraw"), ref enableSoftRedraw))
            {
                _configService.Current.EnableSoftRedraw = enableSoftRedraw;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.Experimental.SoftRedraw.Help"));

            bool enableEventVisibility = _configService.Current.EnableEventVisibility;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.Experimental.EventVisibility"), ref enableEventVisibility))
            {
                _configService.Current.EnableEventVisibility = enableEventVisibility;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.Experimental.EventVisibility.Help"));
        });

        UiSharedService.DrawSectionCard(Loc.Get("Settings.Advanced.Debug"), FontAwesomeIcon.Bug, () =>
        {
#if DEBUG
            if (LastCreatedCharacterData != null && ImGui.TreeNode("Last created character data"))
            {
                foreach (var l in JsonSerializer.Serialize(LastCreatedCharacterData, new JsonSerializerOptions() { WriteIndented = true }).Split('\n'))
                {
                    ImGui.TextUnformatted($"{l}");
                }
                ImGui.TreePop();
            }
#endif
            if (_uiShared.IconTextButton(FontAwesomeIcon.Copy, Loc.Get("Settings.Advanced.Debug.CopyCharaData")))
            {
                if (LastCreatedCharacterData != null)
                    ImGui.SetClipboardText(JsonSerializer.Serialize(LastCreatedCharacterData, new JsonSerializerOptions() { WriteIndented = true }));
                else
                    ImGui.SetClipboardText("ERROR: No created character data, cannot copy.");
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Advanced.Debug.CopyCharaData.Help"));

            ImGuiHelpers.ScaledDummy(2f);

            _uiShared.DrawCombo(Loc.Get("Settings.Advanced.Debug.LogLevel"), Enum.GetValues<LogLevel>(), (l) => l.ToString(), (l) =>
            {
                _configService.Current.LogLevel = l;
                _configService.Save();
            }, _configService.Current.LogLevel);

            ImGuiHelpers.ScaledDummy(2f);

            bool logPerformance = _configService.Current.LogPerformance;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.Debug.LogPerf"), ref logPerformance))
            {
                _configService.Current.LogPerformance = logPerformance;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.Debug.LogPerf.Help"));

            ImGuiHelpers.ScaledDummy(2f);

            bool logPlayerNames = _configService.Current.LogPlayerNames;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.Debug.LogPlayerNames"), ref logPlayerNames))
            {
                _configService.Current.LogPlayerNames = logPlayerNames;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.Debug.LogPlayerNames.Help"));

            ImGuiHelpers.ScaledDummy(2f);

            bool externalSyncReclaim = _configService.Current.ExperimentalExternalSyncReclaim;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.Debug.ExternalSyncReclaim"), ref externalSyncReclaim))
            {
                _configService.Current.ExperimentalExternalSyncReclaim = externalSyncReclaim;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.Debug.ExternalSyncReclaim.Help"));

            using (ImRaii.Disabled(!logPerformance))
            {
                if (_uiShared.IconTextButton(FontAwesomeIcon.StickyNote, Loc.Get("Settings.Advanced.Debug.PrintPerf")))
                    _performanceCollector.PrintPerformanceStats();
                ImGui.SameLine();
                if (_uiShared.IconTextButton(FontAwesomeIcon.StickyNote, Loc.Get("Settings.Advanced.Debug.PrintPerf60")))
                    _performanceCollector.PrintPerformanceStats(60);
            }

            ImGuiHelpers.ScaledDummy(2f);

            // --- Network Diagnostic ---
            bool enableNetDiag = _configService.Current.EnableNetworkDiagnosticLog;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Advanced.Debug.NetworkDiag.Enable"), ref enableNetDiag))
            {
                _configService.Current.EnableNetworkDiagnosticLog = enableNetDiag;
                _configService.Save();
                if (enableNetDiag)
                    _networkDiagnostic.StartLogging();
                else
                    _networkDiagnostic.StopLogging();

                Mediator.Publish(new NotificationMessage(
                    Loc.Get("Settings.Advanced.Debug.NetworkDiag.RestartTitle"),
                    Loc.Get("Settings.Advanced.Debug.NetworkDiag.RestartBody"),
                    UmbraSync.MareConfiguration.Models.NotificationType.Info,
                    TimeSpan.FromSeconds(8)));
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Advanced.Debug.NetworkDiag.Enable.Help"));

            if (enableNetDiag)
            {
                var current = _networkDiagnostic.CurrentFilePath;
                if (!string.IsNullOrEmpty(current))
                {
                    ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture,
                        Loc.Get("Settings.Advanced.Debug.NetworkDiag.CurrentFile"), Path.GetFileName(current)));
                }
            }

            if (_uiShared.IconTextButton(FontAwesomeIcon.FolderOpen, Loc.Get("Settings.Advanced.Debug.NetworkDiag.OpenFolder")))
            {
                try
                {
                    var dir = _networkDiagnostic.LogFilesDirectory;
                    Directory.CreateDirectory(dir);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
                    {
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not open network diag folder");
                }
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Advanced.Debug.NetworkDiag.OpenFolder.Help"));

            ImGuiHelpers.ScaledDummy(2f);

            if (ImGui.TreeNode(Loc.Get("Settings.Advanced.Debug.ActiveBlocks")))
            {
                var onlinePairs = _pairManager.GetOnlineUserPairs();
                foreach (var pair in onlinePairs)
                {
                    if (pair.IsApplicationBlocked)
                    {
                        ImGui.TextUnformatted(pair.PlayerName);
                        ImGui.SameLine();
                        ImGui.TextUnformatted(string.Join(", ", pair.HoldApplicationReasons));
                    }
                }
                ImGui.TreePop();
            }
        });
    }

    private static void EnsureMcdfImportFolder(string mcdfFolder)
    {
        if (!string.IsNullOrEmpty(mcdfFolder) && Directory.Exists(mcdfFolder))
        {
            var importDir = Path.Combine(mcdfFolder, "Import");
            if (!Directory.Exists(importDir))
                Directory.CreateDirectory(importDir);
        }
    }

    /// <summary>
    /// Déplacement du stockage vers un autre dossier. Le copier-coller manuel restait la seule
    /// option pour changer de disque, avec le risque d'oublier de repointer le plugin ensuite.
    /// </summary>
    private void DrawStorageRelocation()
    {
        bool busy = _storageRelocation.IsRunning;
        string currentFolder = _configService.Current.CacheFolder;

        using (ImRaii.Disabled(busy || _cacheMonitor.IsScanRunning || string.IsNullOrEmpty(currentFolder)))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.PeopleCarry, Loc.Get("Settings.Storage.Move.Button")))
            {
                _storageRelocationIssue = StorageFolderIssue.None;
                _uiShared.FileDialogManager.OpenFolderDialog(Loc.Get("Settings.Storage.Move.PickFolder"), (success, path) =>
                {
                    if (!success || string.IsNullOrEmpty(path)) return;

                    _storageRelocationIssue = _storageRelocation.ValidateTarget(path);
                    if (_storageRelocationIssue != StorageFolderIssue.None) return;

                    _ = _storageRelocation.RelocateAsync(path);
                }, _dalamudUtilService.IsWine ? @"Z:\" : @"C:\");
            }
        }
        UiSharedService.AttachToolTip(Loc.Get("Settings.Storage.Move.Tooltip"));

        if (_cacheMonitor.IsScanRunning && !busy)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.Storage.Move.ScanRunning"), ImGuiColors.DalamudYellow);
        }

        if (_storageRelocationIssue != StorageFolderIssue.None)
        {
            UiSharedService.ColorTextWrapped(UiSharedService.GetStorageFolderIssueText(_storageRelocationIssue), UiSharedService.AccentColor);
        }

        if (busy)
        {
            UiSharedService.ColorTextWrapped(string.Format(CultureInfo.CurrentCulture,
                Loc.Get("Settings.Storage.Move.Progress"),
                _storageRelocation.FilesProcessed, _storageRelocation.FilesTotal,
                UiSharedService.ByteToString(_storageRelocation.BytesProcessed),
                UiSharedService.ByteToString(_storageRelocation.BytesTotal),
                _storageRelocation.TargetFolder), ImGuiColors.DalamudYellow);
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.Storage.Move.DoNotClose"), ImGuiColors.DalamudGrey);
        }
        else if (_storageRelocation.LastResult is { } result)
        {
            if (result.Issue != StorageFolderIssue.None)
            {
                UiSharedService.ColorTextWrapped(UiSharedService.GetStorageFolderIssueText(result.Issue), UiSharedService.AccentColor);
            }
            else if (result.Success)
            {
                UiSharedService.ColorTextWrapped(string.Format(CultureInfo.CurrentCulture,
                    Loc.Get("Settings.Storage.Move.Done"), result.MovedFiles,
                    UiSharedService.ByteToString(result.MovedBytes), result.TargetFolder), ImGuiColors.HealerGreen);
            }
            else
            {
                UiSharedService.ColorTextWrapped(string.Format(CultureInfo.CurrentCulture,
                    Loc.Get("Settings.Storage.Move.Partial"), result.MovedFiles, result.FailedFiles,
                    result.SourceFolder), UiSharedService.AccentColor);
            }

            if (result.Issue == StorageFolderIssue.None && !result.SourceEmptied)
            {
                UiSharedService.ColorTextWrapped(string.Format(CultureInfo.CurrentCulture,
                    Loc.Get("Settings.Storage.Move.SourceLeftovers"), result.SourceFolder), ImGuiColors.DalamudGrey);
            }
        }

        ImGuiHelpers.ScaledDummy(new Vector2(5, 5));
    }

    private void DrawHousingContentStorage()
    {
        UiSharedService.BeginSectionCard(Loc.Get("Settings.Storage.Housing.Title"), FontAwesomeIcon.Home);
        UiSharedService.TextWrapped(Loc.Get("Settings.Storage.Housing.Intro"));

        bool clearOnExit = _configService.Current.ClearCacheOnGameExit;
        bool keep = _configService.Current.KeepHousingContent && !clearOnExit;
        using (ImRaii.Disabled(clearOnExit))
        {
            if (ToggleSwitch.Draw(Loc.Get("Settings.Storage.Housing.Keep") + "##keepHousingContent", ref keep))
            {
                _configService.Current.KeepHousingContent = keep;
                _configService.Save();
                if (!keep) _ = Task.Run(_housingContentStore.Clear);
            }
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Storage.Housing.Keep.Help", HousingContentStore.RetentionDays));

        if (_housingContentStore.Usage is not { Count: > 0 } usage) return;

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.Get("Settings.Storage.Housing.Used", usage.Count, UiSharedService.ByteToString(usage.Bytes)));
        ImGui.SameLine();
        if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, Loc.Get("Settings.Storage.Housing.Clear")))
        {
            _ = Task.Run(_housingContentStore.Clear);
        }
        UiSharedService.AttachToolTip(Loc.Get("Settings.Storage.Housing.Clear.Tooltip"));
    }

    private void DrawFileStorageSettings()
    {
        _lastTab = "FileCache";
        DrawSectionHeader(2);

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Storage.Cache.Title"), FontAwesomeIcon.Hdd);
        UiSharedService.TextWrapped(Loc.Get("Settings.Storage.Intro"));

        _uiShared.DrawFileScanState();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.Get("Settings.Storage.Monitoring.Penumbra",
            _cacheMonitor.PenumbraWatcher?.Path ?? Loc.Get("Settings.Storage.Monitoring.None")));
        if (string.IsNullOrEmpty(_cacheMonitor.PenumbraWatcher?.Path))
        {
            ImGui.SameLine();
            using var id = ImRaii.PushId("penumbraMonitor");
            if (_uiShared.IconTextButton(FontAwesomeIcon.ArrowsToCircle, Loc.Get("Settings.Storage.Monitoring.Reinit")))
            {
                _cacheMonitor.StartPenumbraWatcher(_ipcManager.Penumbra.ModDirectory);
            }
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.Get("Settings.Storage.Monitoring.Storage",
            _cacheMonitor.MareWatcher?.Path ?? Loc.Get("Settings.Storage.Monitoring.None")));
        if (string.IsNullOrEmpty(_cacheMonitor.MareWatcher?.Path))
        {
            ImGui.SameLine();
            using var id = ImRaii.PushId("mareMonitor");
            if (_uiShared.IconTextButton(FontAwesomeIcon.ArrowsToCircle, Loc.Get("Settings.Storage.Monitoring.Reinit")))
            {
                _cacheMonitor.StartMareWatcher(_configService.Current.CacheFolder);
            }
        }
        if (_cacheMonitor.MareWatcher == null || _cacheMonitor.PenumbraWatcher == null)
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Play, Loc.Get("Settings.Storage.Monitoring.Resume")))
            {
                _cacheMonitor.StartMareWatcher(_configService.Current.CacheFolder);
                _cacheMonitor.StartPenumbraWatcher(_ipcManager.Penumbra.ModDirectory);
                _cacheMonitor.InvokeScan();
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Storage.Monitoring.Resume.Tooltip"));
        }
        else
        {
            using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
            {
                if (_uiShared.IconTextButton(FontAwesomeIcon.Stop, Loc.Get("Settings.Storage.Monitoring.Stop")))
                {
                    _cacheMonitor.StopMonitoring();
                }
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Storage.Monitoring.Stop.Tooltip")
                + UiSharedService.TooltipSeparator + Loc.Get("Settings.Storage.Monitoring.Stop.Ctrl"));
        }

        _uiShared.DrawCacheDirectorySetting();
        DrawStorageRelocation();
        ImGui.AlignTextToFramePadding();
        if (_cacheMonitor.FileCacheSize >= 0)
            ImGui.TextUnformatted(Loc.Get("Settings.Storage.Used",
                (_cacheMonitor.FileCacheSize / 1024.0 / 1024.0 / 1024.0).ToString("0.00", CultureInfo.CurrentCulture)));
        else
            ImGui.TextUnformatted(Loc.Get("Settings.Storage.Used.Calculating"));
        bool isLinux = _dalamudUtilService.IsWine;
        if (!isLinux)
            ImGui.TextUnformatted(Loc.Get("Settings.Storage.FreeSpace",
                (_cacheMonitor.FileCacheDriveFree / 1024.0 / 1024.0 / 1024.0).ToString("0.00", CultureInfo.CurrentCulture)));
        bool useFileCompactor = _configService.Current.UseCompactor;
        if (!useFileCompactor && !isLinux)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.Storage.Compactor.Hint"), ImGuiColors.DalamudYellow);
        }
        if (isLinux || !_cacheMonitor.StorageisNTFS) ImGui.BeginDisabled();
        if (ToggleSwitch.Draw(Loc.Get("Settings.Storage.Compactor.Enable") + "##useFileCompactor", ref useFileCompactor))
        {
            _configService.Current.UseCompactor = useFileCompactor;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Storage.Compactor.Enable.Help"));

        if (!_fileCompactor.MassCompactRunning)
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.FileArchive, Loc.Get("Settings.Storage.Compactor.CompactAll")))
            {
                _ = Task.Run(() =>
                {
                    _fileCompactor.CompactStorage(compress: true);
                    _cacheMonitor.RecalculateFileCacheSize(CancellationToken.None);
                });
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Storage.Compactor.CompactAll.Tooltip"));
            ImGui.SameLine();
            if (_uiShared.IconTextButton(FontAwesomeIcon.File, Loc.Get("Settings.Storage.Compactor.DecompactAll")))
            {
                _ = Task.Run(() =>
                {
                    _fileCompactor.CompactStorage(compress: false);
                    _cacheMonitor.RecalculateFileCacheSize(CancellationToken.None);
                });
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Storage.Compactor.DecompactAll.Tooltip"));
        }
        else
        {
            UiSharedService.ColorText(Loc.Get("Settings.Storage.Compactor.Running", _fileCompactor.Progress), ImGuiColors.DalamudYellow);
        }
        if (isLinux || !_cacheMonitor.StorageisNTFS)
        {
            ImGui.EndDisabled();
            ImGui.TextUnformatted(Loc.Get("Settings.Storage.Compactor.WindowsOnly"));
        }

        DrawHousingContentStorage();

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Storage.Validation.Title"), FontAwesomeIcon.CheckDouble);
        UiSharedService.TextWrapped(Loc.Get("Settings.Storage.Validation.Intro"));
        using (ImRaii.Disabled(_validationTask != null && !_validationTask.IsCompleted))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Check, Loc.Get("Settings.Storage.Validation.Start")))
            {
                _validationCts?.Cancel();
                _validationCts?.Dispose();
                _validationCts = new();
                var token = _validationCts.Token;
                _validationTask = Task.Run(() => _fileCacheManager.ValidateLocalIntegrity(_validationProgress, token));
            }
        }
        if (_validationTask != null && !_validationTask.IsCompleted)
        {
            ImGui.SameLine();
            if (_uiShared.IconTextButton(FontAwesomeIcon.Times, Loc.Get("Settings.Storage.Validation.Cancel")))
            {
                _validationCts?.Cancel();
            }
        }

        if (_validationTask != null)
        {
            using (ImRaii.PushIndent(20f))
            {
                if (_validationTask.IsCompletedSuccessfully)
                {
                    UiSharedService.TextWrapped(Loc.Get("Settings.Storage.Validation.Done", _validationTask.Result.Count));
                }
                else if (!_validationTask.IsCompleted)
                {

                    UiSharedService.TextWrapped(Loc.Get("Settings.Storage.Validation.Running", _currentProgress.Item1, _currentProgress.Item2));
                    UiSharedService.TextWrapped(Loc.Get("Settings.Storage.Validation.CurrentItem", _currentProgress.Item3.ResolvedFilepath));
                }
            }
        }

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Storage.Clear.Title"), FontAwesomeIcon.Trash);
        UiSharedService.TextWrapped(Loc.Get("Settings.Storage.ClearIntro"));
        ImGui.Indent();
        ThemedCheckbox.Draw("##readClearCache", ref _readClearCache);
        ImGui.SameLine();
        UiSharedService.TextWrapped(Loc.Get("Settings.Storage.ClearDisclaimer"));
        if (!_readClearCache)
            ImGui.BeginDisabled();
        using (ImRaii.Disabled(_clearProgress != null))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, Loc.Get("Settings.Storage.ClearButton")) && _readClearCache)
            {
                _clearProgress = new StorageClearProgress(0, 0, 0, 0);
                _ = Task.Run(ClearLocalStorage);
            }
        }
        UiSharedService.AttachToolTip(Loc.Get("Settings.Storage.ClearTooltip"));
        if (!_readClearCache)
            ImGui.EndDisabled();
        ImGui.Unindent();
        DrawClearProgress();

        ImGuiHelpers.ScaledDummy(4f);
        bool clearOnExit = _configService.Current.ClearCacheOnGameExit;
        using (ImRaii.Disabled(!clearOnExit && !_readClearCache))
        {
            if (ToggleSwitch.Draw(Loc.Get("Settings.Storage.ClearOnExit.Enable") + "##clearCacheOnExit", ref clearOnExit))
            {
                _configService.Current.ClearCacheOnGameExit = clearOnExit;
                _configService.Save();
                if (clearOnExit) _ = Task.Run(_housingContentStore.Clear);
            }
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Storage.ClearOnExit.Enable.Help"));

        UiSharedService.BeginSectionCard(Loc.Get("CharaDataHub.Mcdf.Local.Title"), FontAwesomeIcon.FolderOpen);

        UiSharedService.TextWrapped(Loc.Get("Settings.Storage.McdfFolderDesc"));

        var mcdfFolder = _charaDataConfigService.Current.McdfLocalFolder;
        ImGui.SetNextItemWidth(MathF.Min(400 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 60 * ImGuiHelpers.GlobalScale));
        if (ImGui.InputTextWithHint("##mcdfLocalFolder", Loc.Get("CharaDataHub.Mcdf.Local.FolderPlaceholder"), ref mcdfFolder, 512))
        {
            _charaDataConfigService.Current.McdfLocalFolder = mcdfFolder;
            _charaDataConfigService.Save();
            EnsureMcdfImportFolder(mcdfFolder);
        }
        ImGui.SameLine();
        if (_uiShared.IconButton(FontAwesomeIcon.FolderOpen))
        {
            _uiShared.FileDialogManager.OpenFolderDialog(Loc.Get("CharaDataHub.Mcdf.Local.PickFolder"), (success, path) =>
            {
                if (!success || string.IsNullOrEmpty(path)) return;
                _charaDataConfigService.Current.McdfLocalFolder = path;
                _charaDataConfigService.Save();
                EnsureMcdfImportFolder(path);
            }, Directory.Exists(mcdfFolder) ? mcdfFolder : null);
        }
        UiSharedService.AttachToolTip(Loc.Get("CharaDataHub.Mcdf.Local.PickFolder"));
    }

    private void DrawGeneral()
    {
        if (!string.Equals(_lastTab, "General", StringComparison.OrdinalIgnoreCase))
        {
            _notesSuccessfullyApplied = null;
        }

        _lastTab = "General";
        DrawSectionHeader(0);

        UiSharedService.BeginSectionCard(Loc.Get("Settings.General.Notes.Title"), FontAwesomeIcon.StickyNote);
        if (_uiShared.IconTextButton(FontAwesomeIcon.StickyNote, Loc.Get("Settings.General.Notes.Export")))
        {
            ImGui.SetClipboardText(UiSharedService.GetNotes(_pairManager.DirectPairs.UnionBy(_pairManager.GroupPairs.SelectMany(p => p.Value), p => p.UserData, UserDataComparer.Instance).ToList()));
        }
        if (_uiShared.IconTextButton(FontAwesomeIcon.FileImport, Loc.Get("Settings.General.Notes.Import")))
        {
            _notesSuccessfullyApplied = null;
            var notes = ImGui.GetClipboardText();
            _notesSuccessfullyApplied = _uiShared.ApplyNotesFromClipboard(notes, _overwriteExistingLabels);
        }

        ImGui.SameLine();
        ToggleSwitch.Draw(Loc.Get("Settings.General.Notes.Overwrite"), ref _overwriteExistingLabels);
        _uiShared.DrawHelpText(Loc.Get("Settings.General.Notes.Overwrite.Help"));
        if (_notesSuccessfullyApplied.HasValue && _notesSuccessfullyApplied.Value)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.General.Notes.Imported"), UiSharedService.AccentColor);
        }
        else if (_notesSuccessfullyApplied.HasValue && !_notesSuccessfullyApplied.Value)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.General.Notes.ImportFailed"), UiSharedService.AccentColor);
        }

        var openPopupOnAddition = _configService.Current.OpenPopupOnAdd;

        if (ToggleSwitch.Draw(Loc.Get("Settings.General.Notes.AskOnAdd"), ref openPopupOnAddition))
        {
            _configService.Current.OpenPopupOnAdd = openPopupOnAddition;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.General.Notes.AskOnAdd.Help"));

        UiSharedService.BeginSectionCard(Loc.Get("Settings.General.Language.Title"), FontAwesomeIcon.Language);
        var selectedLanguage = _configService.Current.UiLanguage;
        if (!Loc.IsLanguageAvailable(selectedLanguage))
        {
            selectedLanguage = Loc.CurrentLanguage;
            _configService.Current.UiLanguage = selectedLanguage;
            _configService.Save();
        }

        var languageLabel = Loc.GetLanguageDisplayName(selectedLanguage);
        // Le titre de la section sert de libellé : pas de texte à droite du champ
        ImGui.SetNextItemWidth(MathF.Min(260 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X));
        if (UiSharedService.BeginCombo("##uiLanguage", string.IsNullOrEmpty(languageLabel) ? selectedLanguage : languageLabel))
        {
            foreach (var option in Loc.AvailableLanguages)
            {
                bool isSelected = string.Equals(option.Key, selectedLanguage, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(option.Value, isSelected))
                {
                    _configService.Current.UiLanguage = option.Key;
                    _configService.Save();
                    Loc.SetLanguage(option.Key);
                    selectedLanguage = option.Key;
                }

                if (isSelected)
                {
                    ImGui.SetItemDefaultFocus();
                }
            }
            UiSharedService.EndCombo();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.General.Language.Help"));

        UiSharedService.BeginSectionCard(Loc.Get("Settings.General.Appearance"), FontAwesomeIcon.Palette);
        ImGui.TextUnformatted(Loc.Get("Settings.General.UiGlass"));
        var uiGlass = _configService.Current.UiGlass;
        bool glassReleased = GlassSlider.Draw("##ui_glass", ref uiGlass, 260f * ImGuiHelpers.GlobalScale,
            Loc.Get("Settings.General.UiGlass.Tooltip"));
        _configService.Current.UiGlass = uiGlass;
        if (glassReleased) _configService.Save();

        var clearInGpose = _configService.Current.UiClearGlassInGpose;
        if (ToggleSwitch.Draw(Loc.Get("Settings.General.ClearGlassInGpose"), ref clearInGpose))
        {
            _configService.Current.UiClearGlassInGpose = clearInGpose;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.General.ClearGlassInGpose.Help"));

        UiSharedService.BeginSectionCard(Loc.Get("Settings.General.Display.Title"), FontAwesomeIcon.Desktop);

        var showCharacterNames = _configService.Current.ShowCharacterNames;
        var showVisibleSeparate = _configService.Current.ShowVisibleUsersSeparately;
        var showOfflineSeparate = _configService.Current.ShowOfflineUsersSeparately;
        var showProfiles = _configService.Current.ProfilesShow;
        var showNsfwProfiles = _configService.Current.ProfilesAllowNsfw;
        var showRpNsfwProfiles = _configService.Current.ProfilesAllowRpNsfw;
        var profileDelay = _configService.Current.ProfileDelay;
        var profileOnRight = _configService.Current.ProfilePopoutRight;
        var enableRightClickMenu = _configService.Current.EnableRightClickMenus;
        var enableDtrEntry = _configService.Current.EnableDtrEntry;
        var showUidInDtrTooltip = _configService.Current.ShowUidInDtrTooltip;
        var preferNoteInDtrTooltip = _configService.Current.PreferNoteInDtrTooltip;
        var useColorsInDtr = _configService.Current.UseColorsInDtr;
        var dtrColorsDefault = _configService.Current.DtrColorsDefault;
        var dtrColorsNotConnected = _configService.Current.DtrColorsNotConnected;
        var dtrColorsPairsInRange = _configService.Current.DtrColorsPairsInRange;

        if (ToggleSwitch.Draw("Enable Game Right Click Menu Entries", ref enableRightClickMenu))
        {
            _configService.Current.EnableRightClickMenus = enableRightClickMenu;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This will add Umbra related right click menu entries in the game UI on paired players.");

        if (ToggleSwitch.Draw("Display status and visible pair count in Server Info Bar", ref enableDtrEntry))
        {
            _configService.Current.EnableDtrEntry = enableDtrEntry;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This will add Umbra connection status and visible pair count in the Server Info Bar.\nYou can further configure this through your Dalamud Settings.");

        using (ImRaii.Disabled(!enableDtrEntry))
        {
            using var indent = ImRaii.PushIndent();
            if (ToggleSwitch.Draw("Show visible character's UID in tooltip", ref showUidInDtrTooltip))
            {
                _configService.Current.ShowUidInDtrTooltip = showUidInDtrTooltip;
                _configService.Save();
            }

            if (ToggleSwitch.Draw("Prefer notes over player names in tooltip", ref preferNoteInDtrTooltip))
            {
                _configService.Current.PreferNoteInDtrTooltip = preferNoteInDtrTooltip;
                _configService.Save();
            }

            DrawDtrStyleCombo();

            if (ToggleSwitch.Draw(Loc.Get("Settings.Dtr.ColorCode"), ref useColorsInDtr))
            {
                _configService.Current.UseColorsInDtr = useColorsInDtr;
                _configService.Save();
            }

            using (ImRaii.Disabled(!useColorsInDtr))
            {
                using var indent2 = ImRaii.PushIndent();
                if (InputDtrColors(Loc.Get("Settings.Dtr.Default"), ref dtrColorsDefault))
                {
                    _configService.Current.DtrColorsDefault = dtrColorsDefault;
                    _configService.Save();
                }

                ImGui.SameLine();
                if (InputDtrColors(Loc.Get("Settings.Dtr.NotConnected"), ref dtrColorsNotConnected))
                {
                    _configService.Current.DtrColorsNotConnected = dtrColorsNotConnected;
                    _configService.Save();
                }

                ImGui.SameLine();
                if (InputDtrColors(Loc.Get("Settings.Dtr.PairsInRange"), ref dtrColorsPairsInRange))
                {
                    _configService.Current.DtrColorsPairsInRange = dtrColorsPairsInRange;
                    _configService.Save();
                }

                var dtrColorsInSlot = _configService.Current.DtrColorsInSlot;
                if (InputDtrColors(Loc.Get("Settings.Dtr.InSlotZone"), ref dtrColorsInSlot))
                {
                    _configService.Current.DtrColorsInSlot = dtrColorsInSlot;
                    _configService.Save();
                }

                ImGui.SameLine();
                var dtrColorsLeavingSlot = _configService.Current.DtrColorsLeavingSlot;
                if (InputDtrColors(Loc.Get("Settings.Dtr.LeavingSlot"), ref dtrColorsLeavingSlot))
                {
                    _configService.Current.DtrColorsLeavingSlot = dtrColorsLeavingSlot;
                    _configService.Save();
                }
            }
        }

        var useNameColors = _configService.Current.UseNameColors;
        var nameColors = _configService.Current.NameColors;
        var autoPausedNameColors = _configService.Current.BlockedNameColors;
        if (ToggleSwitch.Draw("Coloriser les plaques de nom des paires", ref useNameColors))
        {
            _configService.Current.UseNameColors = useNameColors;
            _configService.Save();
            _guiHookService.RequestRedraw();
        }

        using (ImRaii.Disabled(!useNameColors))
        {
            using var indent = ImRaii.PushIndent();
            if (InputDtrColors("Couleur du nom", ref nameColors))
            {
                _configService.Current.NameColors = nameColors;
                _configService.Save();
                _guiHookService.RequestRedraw();
            }

            ImGui.SameLine();

            if (InputDtrColors(Loc.Get("Settings.Typing.BlockedNameColor"), ref autoPausedNameColors))
            {
                _configService.Current.BlockedNameColors = autoPausedNameColors;
                _configService.Save();
                _guiHookService.RequestRedraw();
            }
        }

        if (ToggleSwitch.Draw("Show separate Visible group", ref showVisibleSeparate))
        {
            _configService.Current.ShowVisibleUsersSeparately = showVisibleSeparate;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This will show all currently visible users in a special 'Visible' group in the main UI.");

        if (ToggleSwitch.Draw("Show separate Offline group", ref showOfflineSeparate))
        {
            _configService.Current.ShowOfflineUsersSeparately = showOfflineSeparate;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This will show all currently offline users in a special 'Offline' group in the main UI.");

        if (ToggleSwitch.Draw("Show player names", ref showCharacterNames))
        {
            _configService.Current.ShowCharacterNames = showCharacterNames;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This will show character names instead of UIDs when possible");

        if (ToggleSwitch.Draw("Show Profiles on Hover", ref showProfiles))
        {
            Mediator.Publish(new ClearProfileDataMessage());
            _configService.Current.ProfilesShow = showProfiles;
            _configService.Save();
        }
        _uiShared.DrawHelpText("This will show the configured user profile after a set delay");
        ImGui.Indent();
        if (!showProfiles) ImGui.BeginDisabled();
        if (ToggleSwitch.Draw("Popout profiles on the right", ref profileOnRight))
        {
            _configService.Current.ProfilePopoutRight = profileOnRight;
            _configService.Save();
            Mediator.Publish(new CompactUiChange(Vector2.Zero, Vector2.Zero));
        }
        _uiShared.DrawHelpText("Will show profiles on the right side of the main UI");
        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        if (ThemedSlider.Float("Hover Delay", ref profileDelay, 1, 10, step: 0.5f))
        {
            _configService.Current.ProfileDelay = profileDelay;
            _configService.Save();
        }
        _uiShared.DrawHelpText("Delay until the profile should be displayed");
        if (!showProfiles) ImGui.EndDisabled();
        ImGui.Unindent();
        var showRpIdentity = _configService.Current.ShowRpIdentityInPairList;
        if (ToggleSwitch.Draw(Loc.Get("Settings.RpIdentityInPairList"), ref showRpIdentity))
        {
            _configService.Current.ShowRpIdentityInPairList = showRpIdentity;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.RpIdentityInPairList.Help"));
        var tintCards = _configService.Current.TintCardsWithProfileColor;
        if (ToggleSwitch.Draw(Loc.Get("Settings.CardTint"), ref tintCards))
        {
            _configService.Current.TintCardsWithProfileColor = tintCards;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.CardTint.Help"));

        var showTargetTooltip = _configService.Current.ShowTargetProfileTooltip;
        if (ToggleSwitch.Draw(Loc.Get("Settings.TargetTooltip.Enable"), ref showTargetTooltip))
        {
            _configService.Current.ShowTargetProfileTooltip = showTargetTooltip;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.TargetTooltip.Enable.Help"));

        using (ImRaii.Disabled(!showTargetTooltip))
        using (ImRaii.PushIndent())
        {
            var trigger = _configService.Current.TargetProfileTooltipTrigger;
            if (ImGui.RadioButton(Loc.Get("Settings.TargetTooltip.Trigger.OnTarget"), trigger == TargetProfileTooltipTrigger.OnTarget))
            {
                _configService.Current.TargetProfileTooltipTrigger = TargetProfileTooltipTrigger.OnTarget;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.TargetTooltip.Trigger.OnTarget.Help"));

            if (ImGui.RadioButton(Loc.Get("Settings.TargetTooltip.Trigger.OnTargetBarHover"), trigger == TargetProfileTooltipTrigger.OnTargetBarHover))
            {
                _configService.Current.TargetProfileTooltipTrigger = TargetProfileTooltipTrigger.OnTargetBarHover;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.TargetTooltip.Trigger.OnTargetBarHover.Help"));
        }

        var hideTooltipInDuty = _configService.Current.HideTargetProfileTooltipInDuty;
        using (ImRaii.Disabled(!showTargetTooltip))
        {
            if (ToggleSwitch.Draw(Loc.Get("Settings.TargetTooltip.HideInDuty"), ref hideTooltipInDuty))
            {
                _configService.Current.HideTargetProfileTooltipInDuty = hideTooltipInDuty;
                _configService.Save();
            }
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.TargetTooltip.HideInDuty.Help"));

        var showJournalInTooltip = _configService.Current.ShowJournalInTargetTooltip;
        using (ImRaii.Disabled(!showTargetTooltip))
        {
            if (ToggleSwitch.Draw(Loc.Get("Settings.TargetTooltip.Journal"), ref showJournalInTooltip))
            {
                _configService.Current.ShowJournalInTargetTooltip = showJournalInTooltip;
                _configService.Save();
            }
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.TargetTooltip.Journal.Help"));

        if (ToggleSwitch.Draw(Loc.Get("Settings.Profiles.ShowNsfw"), ref showNsfwProfiles))
        {
            Mediator.Publish(new ClearProfileDataMessage());
            _configService.Current.ProfilesAllowNsfw = showNsfwProfiles;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Profiles.ShowNsfw.Help"));

        if (ToggleSwitch.Draw(Loc.Get("Settings.Profiles.ShowRpNsfw"), ref showRpNsfwProfiles))
        {
            Mediator.Publish(new ClearProfileDataMessage());
            _configService.Current.ProfilesAllowRpNsfw = showRpNsfwProfiles;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Profiles.ShowRpNsfw.Help"));

        var disableOptionalPluginWarnings = _configService.Current.DisableOptionalPluginWarnings;
        var shareRpProfile = _configService.Current.ShareRpProfileWithPlugins;
        var onlineNotifs = _configService.Current.ShowOnlineNotifications;
        var onlineNotifsPairsOnly = _configService.Current.ShowOnlineNotificationsOnlyForIndividualPairs;
        var onlineNotifsNamedOnly = _configService.Current.ShowOnlineNotificationsOnlyForNamedPairs;
        UiSharedService.BeginSectionCard(Loc.Get("Settings.General.Notifications.Title"), FontAwesomeIcon.Bell);

        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        _uiShared.DrawCombo("Info Notification Display##settingsUi", (NotificationLocation[])Enum.GetValues(typeof(NotificationLocation)), (i) => i.ToString(),
        (i) =>
        {
            _configService.Current.InfoNotification = i;
            _configService.Save();
        }, _configService.Current.InfoNotification);
        _uiShared.DrawHelpText("The location where \"Info\" notifications will display."
                      + Environment.NewLine + "'Nowhere' will not show any Info notifications"
                      + Environment.NewLine + "'Chat' will print Info notifications in chat"
                      + Environment.NewLine + "'Toast' will show Warning toast notifications in the bottom right corner"
                      + Environment.NewLine + "'Both' will show chat as well as the toast notification");

        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        _uiShared.DrawCombo("Warning Notification Display##settingsUi", (NotificationLocation[])Enum.GetValues(typeof(NotificationLocation)), (i) => i.ToString(),
        (i) =>
        {
            _configService.Current.WarningNotification = i;
            _configService.Save();
        }, _configService.Current.WarningNotification);
        _uiShared.DrawHelpText("The location where \"Warning\" notifications will display."
                              + Environment.NewLine + "'Nowhere' will not show any Warning notifications"
                              + Environment.NewLine + "'Chat' will print Warning notifications in chat"
                              + Environment.NewLine + "'Toast' will show Warning toast notifications in the bottom right corner"
                              + Environment.NewLine + "'Both' will show chat as well as the toast notification");

        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        _uiShared.DrawCombo("Error Notification Display##settingsUi", (NotificationLocation[])Enum.GetValues(typeof(NotificationLocation)), (i) => i.ToString(),
        (i) =>
        {
            _configService.Current.ErrorNotification = i;
            _configService.Save();
        }, _configService.Current.ErrorNotification);
        _uiShared.DrawHelpText("The location where \"Error\" notifications will display."
                              + Environment.NewLine + "'Nowhere' will not show any Error notifications"
                              + Environment.NewLine + "'Chat' will print Error notifications in chat"
                              + Environment.NewLine + "'Toast' will show Error toast notifications in the bottom right corner"
                              + Environment.NewLine + "'Both' will show chat as well as the toast notification");

        if (ToggleSwitch.Draw("Disable optional plugin warnings", ref disableOptionalPluginWarnings))
        {
            _configService.Current.DisableOptionalPluginWarnings = disableOptionalPluginWarnings;
            _configService.Save();
        }
        _uiShared.DrawHelpText("Enabling this will not show any \"Warning\" labeled messages for missing optional plugins.");

        if (ToggleSwitch.Draw("Share RP profile with other Ashfall plugins", ref shareRpProfile))
        {
            _configService.Current.ShareRpProfileWithPlugins = shareRpProfile;
            _configService.Save();
        }
        _uiShared.DrawHelpText("Lets other Ashfall plugins installed on this computer read the RP profile of a visible pair, "
                              + "and present the sheet themselves." + Environment.NewLine
                              + "Nothing leaves this machine, and nothing is revealed that UmbraSync does not already show to that pair."
                              + Environment.NewLine
                              + "Turning this off also brings back the \"Open profile\" entry in the game's context menu.");
        if (ToggleSwitch.Draw("Enable online notifications", ref onlineNotifs))
        {
            _configService.Current.ShowOnlineNotifications = onlineNotifs;
            _configService.Save();
        }
        _uiShared.DrawHelpText("Enabling this will show a small notification (type: Info) in the bottom right corner when pairs go online.");

        using (ImRaii.Disabled(!onlineNotifs))
        {
            using var indent = ImRaii.PushIndent();
            if (ToggleSwitch.Draw("Notify only for individual pairs", ref onlineNotifsPairsOnly))
            {
                _configService.Current.ShowOnlineNotificationsOnlyForIndividualPairs = onlineNotifsPairsOnly;
                _configService.Save();
            }
            _uiShared.DrawHelpText("Enabling this will only show online notifications (type: Info) for individual pairs.");
            if (ToggleSwitch.Draw("Notify only for named pairs", ref onlineNotifsNamedOnly))
            {
                _configService.Current.ShowOnlineNotificationsOnlyForNamedPairs = onlineNotifsNamedOnly;
                _configService.Save();
            }
            _uiShared.DrawHelpText("Enabling this will only show online notifications (type: Info) for pairs where you have set an individual note.");
        }
    }

    private bool _perfUnapplied = false;

    private void DrawRedrawSettings()
    {
        UiSharedService.BeginSectionCard(Loc.Get("Settings.Transfer.Redraw.Title"), FontAwesomeIcon.Redo);

        // Sous-bloc 2 : coordination des redraws Penumbra
        bool enableRedrawCoordination = _configService.Current.EnableRedrawCoordination;
        if (ToggleSwitch.Draw(Loc.Get("Settings.Transfer.RedrawCoordination.Enable"), ref enableRedrawCoordination))
        {
            _configService.Current.EnableRedrawCoordination = enableRedrawCoordination;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.RedrawCoordination.Enable.Help"));

        if (!enableRedrawCoordination) ImGui.BeginDisabled();
        ImGui.Indent();
        int minRedrawIntervalMs = _configService.Current.MinRedrawIntervalMs;
        ImGui.SetNextItemWidth(MathF.Min(200 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        if (ThemedSlider.Int(Loc.Get("Settings.Transfer.RedrawCoordination.MinInterval"), ref minRedrawIntervalMs, 50, 500, step: 10f))
        {
            _configService.Current.MinRedrawIntervalMs = minRedrawIntervalMs;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Transfer.RedrawCoordination.MinInterval.Help"));
        ImGui.Unindent();
        if (!enableRedrawCoordination) ImGui.EndDisabled();
    }

    private const int LowSpecVramMiB = 250;
    private const int LowSpecTrisThousands = 200;
    private const int LowSpecParallelDownloads = 4;

    private void SetLowSpecProfile(bool enabled)
    {
        var perf = _playerPerformanceConfigService.Current;

        if (!enabled)
        {
            var backup = perf.LowSpecPreviousSettings;
            perf.LowSpecProfileEnabled = false;
            perf.LowSpecPreviousSettings = null;

            if (backup != null)
            {
                var shrinkChanged = perf.TextureShrinkMode != backup.TextureShrinkMode;
                perf.AutoPausePlayersExceedingThresholds = backup.AutoPausePlayersExceedingThresholds;
                perf.VRAMSizeAutoPauseThresholdMiB = backup.VRAMSizeAutoPauseThresholdMiB;
                perf.TrisAutoPauseThresholdThousands = backup.TrisAutoPauseThresholdThousands;
                perf.TextureShrinkMode = backup.TextureShrinkMode;
                _configService.Current.ParallelDownloads = backup.ParallelDownloads;
                _configService.Save();
                if (shrinkChanged) _cacheMonitor.ClearSubstStorage();
            }

            _playerPerformanceConfigService.Save();
            Mediator.Publish(new PairProcessingLimitChangedMessage());
            _perfUnapplied = false;
            return;
        }

        perf.LowSpecPreviousSettings ??= new UmbraSync.MareConfiguration.Configurations.LowSpecBackup
        {
            AutoPausePlayersExceedingThresholds = perf.AutoPausePlayersExceedingThresholds,
            VRAMSizeAutoPauseThresholdMiB = perf.VRAMSizeAutoPauseThresholdMiB,
            TrisAutoPauseThresholdThousands = perf.TrisAutoPauseThresholdThousands,
            TextureShrinkMode = perf.TextureShrinkMode,
            ParallelDownloads = _configService.Current.ParallelDownloads,
        };
        perf.LowSpecProfileEnabled = true;

        var shrinkWillChange = perf.TextureShrinkMode != TextureShrinkMode.Always;

        perf.AutoPausePlayersExceedingThresholds = true;
        perf.VRAMSizeAutoPauseThresholdMiB = Math.Min(perf.VRAMSizeAutoPauseThresholdMiB, LowSpecVramMiB);
        perf.TrisAutoPauseThresholdThousands = Math.Min(perf.TrisAutoPauseThresholdThousands, LowSpecTrisThousands);
        perf.TextureShrinkMode = TextureShrinkMode.Always;
        _playerPerformanceConfigService.Save();

        if (_configService.Current.ParallelDownloads > LowSpecParallelDownloads)
        {
            _configService.Current.ParallelDownloads = LowSpecParallelDownloads;
            _configService.Save();
        }

        if (shrinkWillChange) _cacheMonitor.ClearSubstStorage();
        Mediator.Publish(new PairProcessingLimitChangedMessage());
        _perfUnapplied = false;
    }

    private void DrawPerformance()
    {
        DrawSectionHeader(1);

        bool recalculatePerformance = false;
        string? recalculatePerformanceUID = null;

        bool lowSpec = _playerPerformanceConfigService.Current.LowSpecProfileEnabled;

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Performance.LowSpec.Title"), FontAwesomeIcon.Feather);
        UiSharedService.DrawCard("lowspec-profile", () =>
        {
            UiSharedService.TextWrapped(Loc.Get("Settings.Performance.LowSpec.Desc"));
            ImGuiHelpers.ScaledDummy(2f);
            bool enableLowSpec = lowSpec;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Performance.LowSpec.Toggle"), ref enableLowSpec))
            {
                SetLowSpecProfile(enableLowSpec);
                recalculatePerformance = true;
            }
            UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.Performance.LowSpec.Help"),
                LowSpecVramMiB, LowSpecTrisThousands, LowSpecParallelDownloads));
            if (lowSpec)
            {
                ImGuiHelpers.ScaledDummy(2f);
                UiSharedService.ColorTextWrapped(Loc.Get("Settings.Performance.LowSpec.ActiveNote"), UiSharedService.AccentColor);
            }
        }, background: UiSharedService.ThemeHighlightBg, border: UiSharedService.AccentColor);

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Performance.Global.Title"), FontAwesomeIcon.SlidersH);

        bool showSelfAnalysisWarnings = _playerPerformanceConfigService.Current.ShowSelfAnalysisWarnings;
        if (ToggleSwitch.Draw("Display self-analysis warnings", ref showSelfAnalysisWarnings))
        {
            _playerPerformanceConfigService.Current.ShowSelfAnalysisWarnings = showSelfAnalysisWarnings;
            _playerPerformanceConfigService.Save();
        }
        _uiShared.DrawHelpText("Disable to suppress UmbraSync chat warnings when your character exceeds the self-analysis thresholds.");

        bool alwaysShrinkTextures = _playerPerformanceConfigService.Current.TextureShrinkMode == TextureShrinkMode.Always;
        bool deleteOriginalTextures = _playerPerformanceConfigService.Current.TextureShrinkDeleteOriginal;

        using (ImRaii.Disabled(deleteOriginalTextures || lowSpec))
        {
            if (ToggleSwitch.Draw("Shrink downloaded textures", ref alwaysShrinkTextures))
            {
                if (alwaysShrinkTextures)
                    _playerPerformanceConfigService.Current.TextureShrinkMode = TextureShrinkMode.Always;
                else
                    _playerPerformanceConfigService.Current.TextureShrinkMode = TextureShrinkMode.Never;
                _playerPerformanceConfigService.Save();
                recalculatePerformance = true;
                _cacheMonitor.ClearSubstStorage();
            }
        }
        _uiShared.DrawHelpText("Automatically shrinks texture resolution of synced players to reduce VRAM utilization." + UiSharedService.TooltipSeparator
            + "Texture Size Limit (DXT/BC5/BC7 Compressed): 2048x2048" + Environment.NewLine
            + "Texture Size Limit (A8R8G8B8 Uncompressed): 1024x1024" + UiSharedService.TooltipSeparator
            + "Enable to reduce lag in large crowds." + Environment.NewLine
            + "Disable this for higher quality during GPose.");

        using (ImRaii.Disabled(!alwaysShrinkTextures || _cacheMonitor.FileCacheSize < 0))
        {
            using var indent = ImRaii.PushIndent();
            if (ToggleSwitch.Draw("Delete original textures from disk", ref deleteOriginalTextures))
            {
                _playerPerformanceConfigService.Current.TextureShrinkDeleteOriginal = deleteOriginalTextures;
                _playerPerformanceConfigService.Save();
                _ = Task.Run(() =>
                {
                    _cacheMonitor.DeleteSubstOriginals();
                    _cacheMonitor.RecalculateFileCacheSize(CancellationToken.None);
                });
            }
            _uiShared.DrawHelpText("Deletes original, full-sized, textures from disk after downloading and shrinking." + UiSharedService.TooltipSeparator
                + "Caution!!! This will cause a re-download of all textures when the shrink option is disabled.");
        }

        ImGui.Dummy(new Vector2(5));
        bool useBc7 = _playerPerformanceConfigService.Current.TextureCompressionMode != TextureCompressionMode.AlwaysSourceQuality;
        if (ToggleSwitch.Draw(Loc.Get("Settings.Performance.Bc7.Use"), ref useBc7))
        {
            _playerPerformanceConfigService.Current.TextureCompressionMode = useBc7
                ? TextureCompressionMode.AlwaysCompressed
                : TextureCompressionMode.AlwaysSourceQuality;
            _playerPerformanceConfigService.Save();
            recalculatePerformance = true;
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Performance.Bc7.Help1") + UiSharedService.TooltipSeparator
            + Loc.Get("Settings.Performance.Bc7.Help2"));

        using (ImRaii.Disabled(!useBc7))
        {
            using var indent = ImRaii.PushIndent();
            UiSharedService.TextWrapped(Loc.Get("Settings.Performance.Bc7.OverrideDesc"));
            var ovAvail = ImGui.GetContentRegionAvail().X;
            var overrideList = _playerPerformanceConfigService.Current.UIDsToOverride;
            var comboWidth = MathF.Min(240 * ImGuiHelpers.GlobalScale, ovAvail * 0.6f);
            ImGui.SetNextItemWidth(comboWidth);
            ImGui.InputTextWithHint("##bc7pairsearch", Loc.Get("Settings.Performance.Bc7.SearchHint"), ref _bc7PairSearch, 50);
            bool showResults = ImGui.IsItemActive();

            var search = _bc7PairSearch.Trim();
            if (showResults || search.Length > 0)
            {
                var candidates = _pairManager.DirectPairs
                    .Where(p => !overrideList.Contains(p.UserData.UID, StringComparer.Ordinal))
                    .Where(p => string.IsNullOrEmpty(search)
                        || (p.UserData.UID?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (p.UserData.Alias?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (p.GetNote()?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (p.PlayerName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
                    .OrderBy(p => p.GetNoteOrName() ?? p.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase)
                    .Take(50)
                    .ToList();

                using var results = ImRaii.ListBox("##bc7pairresults", new Vector2(comboWidth, 5 * ImGui.GetTextLineHeightWithSpacing()));
                if (results)
                {
                    if (candidates.Count == 0)
                    {
                        ImGui.TextDisabled(Loc.Get("Settings.Performance.Bc7.NoMatch"));
                    }
                    foreach (var p in candidates)
                    {
                        var label = $"{p.GetNoteOrName() ?? p.UserData.AliasOrUID} ({p.UserData.UID})";
                        if (ImGui.Selectable(label + "##bc7add" + p.UserData.UID))
                        {
                            overrideList.Add(p.UserData.UID);
                            _playerPerformanceConfigService.Save();
                            recalculatePerformance = true;
                            recalculatePerformanceUID = p.UserData.UID;
                            _bc7PairSearch = string.Empty;
                        }
                    }
                }
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Performance.Bc7.AddUidHelp"));

            if (_selectedBc7OverrideEntry > overrideList.Count - 1)
                _selectedBc7OverrideEntry = -1;
            ImGui.SetNextItemWidth(MathF.Min(200 * ImGuiHelpers.GlobalScale, ovAvail * 0.5f));
            using (var lb = ImRaii.ListBox("##bc7overridelist"))
            {
                if (lb)
                {
                    for (int i = 0; i < overrideList.Count; i++)
                    {
                        var uid = overrideList[i];
                        var pairName = _pairManager.DirectPairs
                            .FirstOrDefault(p => string.Equals(p.UserData.UID, uid, StringComparison.Ordinal))?.GetNoteOrName();
                        var label = string.IsNullOrEmpty(pairName) ? uid : $"{pairName} ({uid})";
                        if (ImGui.Selectable(label + "##bc7ov" + i, _selectedBc7OverrideEntry == i))
                            _selectedBc7OverrideEntry = i;
                    }
                }
            }
            using (ImRaii.Disabled(_selectedBc7OverrideEntry == -1))
            {
                using var pushId = ImRaii.PushId("deleteSelectedBc7Override");
                if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, Loc.Get("Settings.Performance.Bc7.DeleteUid")))
                {
                    var removed = overrideList[_selectedBc7OverrideEntry];
                    overrideList.RemoveAt(_selectedBc7OverrideEntry);
                    if (_selectedBc7OverrideEntry > overrideList.Count - 1)
                        --_selectedBc7OverrideEntry;
                    _playerPerformanceConfigService.Save();
                    recalculatePerformance = true;
                    recalculatePerformanceUID = removed;
                }
            }
        }

        var totalVramBytes = _pairManager.GetOnlineUserPairs().Where(p => p.IsVisible && p.LastAppliedApproximateVRAMBytes > 0).Sum(p => p.LastAppliedApproximateVRAMBytes);

        ImGui.TextUnformatted("Current VRAM utilization by all nearby players:");
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor, totalVramBytes < 2.0 * 1024.0 * 1024.0 * 1024.0))
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow, totalVramBytes >= 4.0 * 1024.0 * 1024.0 * 1024.0))
        using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor, totalVramBytes >= 6.0 * 1024.0 * 1024.0 * 1024.0))
            ImGui.TextUnformatted($"{totalVramBytes / 1024.0 / 1024.0 / 1024.0:0.00} GiB");

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Performance.Limits.Title"), FontAwesomeIcon.TachometerAlt);
        bool autoPause = _playerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds;
        using (ImRaii.Disabled(lowSpec))
        {
            if (ToggleSwitch.Draw("Automatically block players exceeding thresholds", ref autoPause))
            {
                _playerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds = autoPause;
                _playerPerformanceConfigService.Save();
                recalculatePerformance = true;
            }
        }
        _uiShared.DrawHelpText("When enabled, it will automatically block the modded appearance of all players that exceed the thresholds defined below." + Environment.NewLine
            + "Will print a warning in chat when a player is blocked automatically.");
        using (ImRaii.Disabled(!autoPause))
        {
            using var indent = ImRaii.PushIndent();
            var notifyDirectPairs = _playerPerformanceConfigService.Current.NotifyAutoPauseDirectPairs;
            var notifyGroupPairs = _playerPerformanceConfigService.Current.NotifyAutoPauseGroupPairs;
            if (ToggleSwitch.Draw("Display auto-block warnings for individual pairs", ref notifyDirectPairs))
            {
                _playerPerformanceConfigService.Current.NotifyAutoPauseDirectPairs = notifyDirectPairs;
                _playerPerformanceConfigService.Save();
            }
            if (ToggleSwitch.Draw("Display auto-block warnings for syncshell pairs", ref notifyGroupPairs))
            {
                _playerPerformanceConfigService.Current.NotifyAutoPauseGroupPairs = notifyGroupPairs;
                _playerPerformanceConfigService.Save();
            }
            var vramAuto = _playerPerformanceConfigService.Current.VRAMSizeAutoPauseThresholdMiB;
            var trisAuto = _playerPerformanceConfigService.Current.TrisAutoPauseThresholdThousands;
            using var lowSpecLock = ImRaii.Disabled(lowSpec);
            ImGui.SetNextItemWidth(MathF.Min(100 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X * 0.3f));
            if (ImGui.InputInt("Auto Block VRAM threshold", ref vramAuto))
            {
                _playerPerformanceConfigService.Current.VRAMSizeAutoPauseThresholdMiB = vramAuto;
                _playerPerformanceConfigService.Save();
                _perfUnapplied = true;
            }
            ImGui.SameLine();
            ImGui.Text("(MiB)");
            _uiShared.DrawHelpText("When a loading in player and their VRAM usage exceeds this amount, automatically blocks the synced player." + UiSharedService.TooltipSeparator
                + "Default: 500 MiB");
            ImGui.SetNextItemWidth(MathF.Min(100 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X * 0.3f));
            if (ImGui.InputInt("Auto Block Triangle threshold", ref trisAuto))
            {
                _playerPerformanceConfigService.Current.TrisAutoPauseThresholdThousands = trisAuto;
                _playerPerformanceConfigService.Save();
                _perfUnapplied = true;
            }
            ImGui.SameLine();
            ImGui.Text("(thousand triangles)");
            _uiShared.DrawHelpText("When a loading in player and their triangle count exceeds this amount, automatically blocks the synced player." + UiSharedService.TooltipSeparator
                + "Default: 400 thousand");
            using (ImRaii.Disabled(!_perfUnapplied))
            {
                if (ImGui.Button("Apply Changes Now"))
                {
                    recalculatePerformance = true;
                    _perfUnapplied = false;
                }
            }
        }

        #region Whitelist
        DrawRedrawSettings();

        UiSharedService.BeginSectionCard(Loc.Get("Settings.Performance.Whitelist.Title"), FontAwesomeIcon.UserCheck);
        bool ignoreDirectPairs = _playerPerformanceConfigService.Current.IgnoreDirectPairs;
        if (ToggleSwitch.Draw("Whitelist all individual pairs", ref ignoreDirectPairs))
        {
            _playerPerformanceConfigService.Current.IgnoreDirectPairs = ignoreDirectPairs;
            _playerPerformanceConfigService.Save();
            recalculatePerformance = true;
        }
        _uiShared.DrawHelpText("Individual pairs will never be affected by auto blocks.");
        ImGui.Dummy(new Vector2(5));
        UiSharedService.TextWrapped("The entries in the list below will be not have auto block thresholds enforced.");
        var whitelistAvail = ImGui.GetContentRegionAvail().X;
        float whitelistRightCol = MathF.Min(240 * ImGuiHelpers.GlobalScale, whitelistAvail * 0.55f);
        ImGui.SetNextItemWidth(MathF.Min(200 * ImGuiHelpers.GlobalScale, whitelistAvail * 0.5f));
        var whitelistPos = ImGui.GetCursorPos();
        ImGui.SetCursorPosX(whitelistRightCol);
        ImGui.InputText("##whitelistuid", ref _uidToAddForIgnore, 20);
        using (ImRaii.Disabled(string.IsNullOrEmpty(_uidToAddForIgnore)))
        {
            ImGui.SetCursorPosX(whitelistRightCol);
            if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to whitelist"))
            {
                if (!_serverConfigurationManager.IsUidWhitelisted(_uidToAddForIgnore))
                {
                    _serverConfigurationManager.AddWhitelistUid(_uidToAddForIgnore);
                    recalculatePerformance = true;
                    recalculatePerformanceUID = _uidToAddForIgnore;
                }
                _uidToAddForIgnore = string.Empty;
            }
        }
        ImGui.SetCursorPosX(whitelistRightCol);
        _uiShared.DrawHelpText("Hint: UIDs are case sensitive.\nVanity IDs are also acceptable.");
        ImGui.Dummy(new Vector2(10));
        var playerList = _serverConfigurationManager.Whitelist;
        if (_selectedEntry > playerList.Count - 1)
            _selectedEntry = -1;
        ImGui.SetNextItemWidth(MathF.Min(200 * ImGuiHelpers.GlobalScale, whitelistAvail * 0.5f));
        ImGui.SetCursorPosY(whitelistPos.Y);
        using (var lb = ImRaii.ListBox("##whitelist"))
        {
            if (lb)
            {
                for (int i = 0; i < playerList.Count; i++)
                {
                    bool shouldBeSelected = _selectedEntry == i;
                    if (ImGui.Selectable(playerList[i] + "##" + i, shouldBeSelected))
                    {
                        _selectedEntry = i;
                    }
                    string? lastSeenName = _serverConfigurationManager.GetNameForUid(playerList[i]);
                    if (lastSeenName != null)
                    {
                        ImGui.SameLine();
                        _uiShared.IconText(FontAwesomeIcon.InfoCircle);
                        UiSharedService.AttachToolTip($"Last seen name: {lastSeenName}");
                    }
                }
            }
        }
        using (ImRaii.Disabled(_selectedEntry == -1))
        {
            using var pushId = ImRaii.PushId("deleteSelectedWhitelist");
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID"))
            {
                _serverConfigurationManager.RemoveWhitelistUid(_serverConfigurationManager.Whitelist[_selectedEntry]);
                if (_selectedEntry > playerList.Count - 1)
                    --_selectedEntry;
                _playerPerformanceConfigService.Save();
                recalculatePerformance = true;
            }
        }
        #endregion Whitelist

        #region Blacklist
        UiSharedService.BeginSectionCard(Loc.Get("Settings.Performance.Blacklist.Title"), FontAwesomeIcon.UserSlash);
        UiSharedService.TextWrapped("The entries in the list below will never have their characters displayed.");
        var blacklistAvail = ImGui.GetContentRegionAvail().X;
        float blacklistRightCol = MathF.Min(240 * ImGuiHelpers.GlobalScale, blacklistAvail * 0.55f);
        ImGui.SetNextItemWidth(MathF.Min(200 * ImGuiHelpers.GlobalScale, blacklistAvail * 0.5f));
        var blacklistPos = ImGui.GetCursorPos();
        ImGui.SetCursorPosX(blacklistRightCol);
        ImGui.InputText("##uid", ref _uidToAddForIgnoreBlacklist, 20);
        using (ImRaii.Disabled(string.IsNullOrEmpty(_uidToAddForIgnoreBlacklist)))
        {
            ImGui.SetCursorPosX(blacklistRightCol);
            if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to blacklist"))
            {
                if (!_serverConfigurationManager.IsUidBlacklisted(_uidToAddForIgnoreBlacklist))
                {
                    _serverConfigurationManager.AddBlacklistUid(_uidToAddForIgnoreBlacklist);
                    recalculatePerformance = true;
                    recalculatePerformanceUID = _uidToAddForIgnoreBlacklist;
                }
                _uidToAddForIgnoreBlacklist = string.Empty;
            }
        }
        _uiShared.DrawHelpText("Hint: UIDs are case sensitive.\nVanity IDs are also acceptable.");
        ImGui.Dummy(new Vector2(10));
        var blacklist = _serverConfigurationManager.Blacklist;
        if (_selectedEntryBlacklist > blacklist.Count - 1)
            _selectedEntryBlacklist = -1;
        ImGui.SetNextItemWidth(MathF.Min(200 * ImGuiHelpers.GlobalScale, blacklistAvail * 0.5f));
        ImGui.SetCursorPosY(blacklistPos.Y);
        using (var lb = ImRaii.ListBox("##blacklist"))
        {
            if (lb)
            {
                for (int i = 0; i < blacklist.Count; i++)
                {
                    bool shouldBeSelected = _selectedEntryBlacklist == i;
                    if (ImGui.Selectable(blacklist[i] + "##BL" + i, shouldBeSelected))
                    {
                        _selectedEntryBlacklist = i;
                    }
                    string? lastSeenName = _serverConfigurationManager.GetNameForUid(blacklist[i]);
                    if (lastSeenName != null)
                    {
                        ImGui.SameLine();
                        _uiShared.IconText(FontAwesomeIcon.InfoCircle);
                        UiSharedService.AttachToolTip($"Last seen name: {lastSeenName}");
                    }
                }
            }
        }
        using (ImRaii.Disabled(_selectedEntryBlacklist == -1))
        {
            using var pushId = ImRaii.PushId("deleteSelectedBlacklist");
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID"))
            {
                _serverConfigurationManager.RemoveBlacklistUid(_serverConfigurationManager.Blacklist[_selectedEntryBlacklist]);
                if (_selectedEntryBlacklist > blacklist.Count - 1)
                    --_selectedEntryBlacklist;
                _playerPerformanceConfigService.Save();
                recalculatePerformance = true;
            }
        }
        #endregion Blacklist

        if (recalculatePerformance)
            Mediator.Publish(new RecalculatePerformanceMessage(recalculatePerformanceUID));
    }

    private static bool InputDtrColors(string label, ref DtrEntry.Colors colors)
    {
        using var id = ImRaii.PushId(label);
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var foregroundColor = ConvertColor(colors.Foreground);
        var glowColor = ConvertColor(colors.Glow);

        var ret = ImGui.ColorEdit3("###foreground", ref foregroundColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel | ImGuiColorEditFlags.Uint8);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Foreground Color - Set to pure black (#000000) to use the default color");

        ImGui.SameLine(0.0f, innerSpacing);
        ret |= ImGui.ColorEdit3("###glow", ref glowColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel | ImGuiColorEditFlags.Uint8);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Glow Color - Set to pure black (#000000) to use the default color");

        ImGui.SameLine(0.0f, innerSpacing);
        ImGui.TextUnformatted(label);

        if (ret)
            colors = new(ConvertBackColor(foregroundColor), ConvertBackColor(glowColor));

        return ret;

        static Vector3 ConvertColor(uint color)
            => unchecked(new((byte)color / 255.0f, (byte)(color >> 8) / 255.0f, (byte)(color >> 16) / 255.0f));

        static uint ConvertBackColor(Vector3 color)
            => byte.CreateSaturating(color.X * 255.0f) | ((uint)byte.CreateSaturating(color.Y * 255.0f) << 8) | ((uint)byte.CreateSaturating(color.Z * 255.0f) << 16);
    }

    private void DrawServerConfiguration()
    {
        _lastTab = "Compte";
        DrawSectionHeader(6);

        DrawAshfallConnectSection();
        DrawCustomIdSection();

        var idx = _serverConfigurationManager.CurrentServerIndex;
        var playerName = _dalamudUtilService.GetPlayerName();
        var playerWorldId = _dalamudUtilService.GetHomeWorldId();
        var worldData = _uiShared.WorldData.OrderBy(u => u.Value, StringComparer.Ordinal).ToDictionary(k => k.Key, k => k.Value);
        string playerWorldName = worldData.GetValueOrDefault((ushort)playerWorldId, $"{playerWorldId}");

        var selectedServer = _serverConfigurationManager.GetServerByIndex(idx);

            Vector4 accent = UiSharedService.AccentColor;
            if (accent.W <= 0f) accent = ImGuiColors.ParsedPurple;

            var labels = new[] { Loc.Get("Settings.Account.Tab.Characters"), Loc.Get("Settings.Account.Tab.SecretKeys") };
            var icons = new[] { FontAwesomeIcon.Users, FontAwesomeIcon.Key };
            const float btnH = 32f;
            const float btnSpacing = 8f;
            const float rounding = 4f;
            const float iconTextGap = 6f;

            var dl = ImGui.GetWindowDrawList();
            var availWidth = ImGui.GetContentRegionAvail().X;
            var btnW = (availWidth - btnSpacing * (labels.Length - 1)) / labels.Length;

            var borderColor = UiSharedService.ThemeButtonActive;
            var bgColor = UiSharedService.WithAlpha(UiSharedService.ThemeWindowBg, 0.9f);
            var hoverBg = UiSharedService.ThemeButtonBg;

            for (int t = 0; t < labels.Length; t++)
            {
                if (t > 0) ImGui.SameLine(0, btnSpacing);

                var p = ImGui.GetCursorScreenPos();
                bool clicked = ImGui.InvisibleButton($"##accountTab_{t}", new Vector2(btnW, btnH));
                bool hovered = ImGui.IsItemHovered();
                bool isActive = _serverConfigTab == t;

                Vector4 bg;
                if (isActive) bg = accent;
                else if (hovered) bg = hoverBg;
                else bg = bgColor;
                dl.AddRectFilled(p, p + new Vector2(btnW, btnH), ImGui.GetColorU32(bg), rounding);
                if (!isActive)
                    dl.AddRect(p, p + new Vector2(btnW, btnH), ImGui.GetColorU32(borderColor with { W = hovered ? 0.9f : 0.5f }), rounding);

                ImGui.PushFont(UiBuilder.IconFont);
                var iconStr = icons[t].ToIconString();
                var iconSz = ImGui.CalcTextSize(iconStr);
                ImGui.PopFont();

                var labelSz = ImGui.CalcTextSize(labels[t]);
                var totalW = iconSz.X + iconTextGap + labelSz.X;
                var startX = p.X + (btnW - totalW) / 2f;

                Vector4 textColor;
                if (isActive) textColor = UiSharedService.ThemeNavTextActive;
                else if (hovered) textColor = UiSharedService.ThemeNavTextHovered;
                else textColor = UiSharedService.ThemeNavText;
                var textColorU32 = ImGui.GetColorU32(textColor);

                ImGui.PushFont(UiBuilder.IconFont);
                dl.AddText(new Vector2(startX, p.Y + (btnH - iconSz.Y) / 2f), textColorU32, iconStr);
                ImGui.PopFont();

                dl.AddText(new Vector2(startX + iconSz.X + iconTextGap, p.Y + (btnH - labelSz.Y) / 2f), textColorU32, labels[t]);

                if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (clicked) _serverConfigTab = t;
            }

            ImGuiHelpers.ScaledDummy(4f);

            if (_serverConfigTab == 0)
            {
                if (selectedServer.SecretKeys.Count > 0)
                {
                    int i = 0;
                    foreach (var item in selectedServer.Authentications.ToList())
                    {
                        bool thisIsYou = string.Equals(playerName, item.CharacterName, StringComparison.OrdinalIgnoreCase)
                            && playerWorldId == item.WorldId;

                        if (!worldData.TryGetValue((ushort)item.WorldId, out string? worldPreview))
                            worldPreview = worldData.First().Value;

                        UiSharedService.DrawCard($"chara-{i}", () =>
                        {
                            using var charaId = ImRaii.PushId("selectedChara" + i);
                            var cardWidth = ImGui.GetContentRegionAvail().X;

                            // Character name row
                            _uiShared.IconText(thisIsYou ? FontAwesomeIcon.Star : FontAwesomeIcon.User);
                            if (thisIsYou)
                                UiSharedService.AttachToolTip(Loc.Get("Settings.Account.Characters.Current"));
                            ImGui.SameLine();
                            ImGui.TextUnformatted($"{item.CharacterName} @ {worldPreview}");

                            // Key selector
                            _uiShared.IconText(FontAwesomeIcon.Key);
                            ImGui.SameLine();
                            var comboWidth = cardWidth - ImGui.GetCursorPosX() + ImGui.GetWindowContentRegionMin().X;
                            ImGui.SetNextItemWidth(comboWidth);

                            string selectedKeyName = string.Empty;
                            if (selectedServer.SecretKeys.TryGetValue(item.SecretKeyIdx, out var selectedKey))
                                selectedKeyName = selectedKey.FriendlyName;
                            if (UiSharedService.BeginCombo($"##combo{i}", selectedKeyName))
                            {
                                foreach (var key in selectedServer.SecretKeys)
                                {
                                    if (ImGui.Selectable($"{key.Value.FriendlyName}##{i}", key.Key == item.SecretKeyIdx)
                                        && key.Key != item.SecretKeyIdx)
                                    {
                                        item.SecretKeyIdx = key.Key;
                                        _serverConfigurationManager.Save();
                                    }
                                }
                                UiSharedService.EndCombo();
                            }

                            // Delete button
                            ImGuiHelpers.ScaledDummy(2f);
                            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, Loc.Get("Settings.Account.Characters.DeleteAssignment")))
                                _serverConfigurationManager.RemoveCharacterFromServer(idx, item);
                        });

                        ImGuiHelpers.ScaledDummy(2f);
                        i++;
                    }

                    using (_ = ImRaii.Disabled(selectedServer.Authentications.Exists(c =>
                            string.Equals(c.CharacterName, _uiShared.PlayerName, StringComparison.Ordinal)
                                && c.WorldId == _uiShared.WorldId
                    )))
                    {
                        if (_uiShared.IconTextButton(FontAwesomeIcon.UserPlus, Loc.Get("Settings.Account.Characters.AddCurrent")))
                        {
                            _serverConfigurationManager.AddCurrentCharacterToServer(idx);
                        }
                    }
                }
                else
                {
                    UiSharedService.ColorTextWrapped(Loc.Get("Settings.Account.Characters.NeedKey"), ImGuiColors.DalamudYellow);
                }

            }

            if (_serverConfigTab == 1)
            {
                foreach (var item in selectedServer.SecretKeys.ToList())
                {
                    var keyInUse = selectedServer.Authentications.Exists(p => p.SecretKeyIdx == item.Key);

                    UiSharedService.DrawCard($"secret-key-{item.Key}", () =>
                    {
                        using var id = ImRaii.PushId("key" + item.Key);
                        var cardWidth = ImGui.GetContentRegionAvail().X;

                        // Header: name + lock icon
                        var friendlyName = item.Value.FriendlyName;
                        _uiShared.IconText(keyInUse ? FontAwesomeIcon.Lock : FontAwesomeIcon.LockOpen);
                        if (keyInUse)
                            UiSharedService.AttachToolTip(Loc.Get("Settings.Account.Keys.InUseWarning"));
                        ImGui.SameLine();
                        var inputWidth = cardWidth - ImGui.GetCursorPosX() + ImGui.GetWindowContentRegionMin().X;
                        ImGui.SetNextItemWidth(inputWidth);
                        if (ImGui.InputText("##name", ref friendlyName, 255))
                        {
                            item.Value.FriendlyName = friendlyName;
                            _serverConfigurationManager.Save();
                        }

                        // Secret key (revealed on hover)
                        var key = item.Value.Key;
                        bool isRevealed = _hoveredSecretKeys.Contains(item.Key);
                        _uiShared.IconText(FontAwesomeIcon.Key);
                        ImGui.SameLine();
                        ImGui.SetNextItemWidth(inputWidth);
                        var flags = isRevealed ? ImGuiInputTextFlags.None : ImGuiInputTextFlags.Password;
                        if (keyInUse) flags |= ImGuiInputTextFlags.ReadOnly;
                        if (ImGui.InputText("##secret", ref key, 64, flags))
                        {
                            item.Value.Key = key;
                            _serverConfigurationManager.Save();
                        }
                        if (ImGui.IsItemHovered())
                            _hoveredSecretKeys.Add(item.Key);
                        else
                            _hoveredSecretKeys.Remove(item.Key);

                        // Action buttons row
                        ImGuiHelpers.ScaledDummy(2f);
                        bool thisIsYou = selectedServer.Authentications.Any(a =>
                            a.SecretKeyIdx == item.Key
                                && string.Equals(a.CharacterName, _uiShared.PlayerName, StringComparison.OrdinalIgnoreCase)
                                && a.WorldId == playerWorldId
                        );
                        bool disableAssignment = thisIsYou || item.Value.Key.IsNullOrEmpty();

                        using (_ = ImRaii.Disabled(disableAssignment))
                        {
                            if (_uiShared.IconTextButton(FontAwesomeIcon.User, Loc.Get("Settings.Account.Keys.AssignCurrent")))
                            {
                                var currentAssignment = selectedServer.Authentications.Find(a =>
                                    string.Equals(a.CharacterName, _uiShared.PlayerName, StringComparison.OrdinalIgnoreCase)
                                        && a.WorldId == playerWorldId
                                );
                                if (currentAssignment == null)
                                {
                                    selectedServer.Authentications.Add(new Authentication()
                                    {
                                        CharacterName = playerName,
                                        WorldId = playerWorldId,
                                        SecretKeyIdx = item.Key
                                    });
                                }
                                else
                                {
                                    currentAssignment.SecretKeyIdx = item.Key;
                                }
                            }
                            if (!disableAssignment)
                                UiSharedService.AttachToolTip(string.Format(Loc.Get("Settings.Account.Keys.UseKeyFor"), playerName, playerWorldName));
                            else if (thisIsYou)
                                UiSharedService.AttachToolTip(Loc.Get("Settings.Account.Characters.Current"));
                        }

                        ImGui.SameLine();
                        if (_uiShared.IconTextButton(FontAwesomeIcon.FileExport, Loc.Get("Settings.Account.Keys.ExportOne")))
                        {
                            var singleKey = item.Value;
                            var safeName = string.IsNullOrWhiteSpace(singleKey.FriendlyName) ? "key" : singleKey.FriendlyName.Replace(" ", "_");
                            _uiShared.FileDialogManager.SaveFileDialog(Loc.Get("Settings.Account.Keys.ExportOne.Dialog"), ".json",
                                $"umbra-key-{safeName}.json", ".json", (success, path) =>
                            {
                                if (!success) return;
                                var exportData = new[] { new { singleKey.FriendlyName, singleKey.Key } };
                                File.WriteAllText(path, JsonSerializer.Serialize(exportData, new JsonSerializerOptions { WriteIndented = true }));
                            });
                        }

                        ImGui.SameLine();
                        using (_ = ImRaii.Disabled(keyInUse))
                        {
                            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, Loc.Get("Settings.Account.Keys.Delete")) && UiSharedService.CtrlPressed())
                            {
                                selectedServer.SecretKeys.Remove(item.Key);
                                _serverConfigurationManager.Save();
                            }
                            if (!keyInUse)
                                UiSharedService.AttachToolTip(Loc.Get("Settings.Account.Keys.DeleteHelp"));
                        }
                    });

                    ImGuiHelpers.ScaledDummy(2f);
                }

                if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, Loc.Get("Settings.Account.Keys.AddNew")))
                {
                    selectedServer.SecretKeys.Add(selectedServer.SecretKeys.Any() ? selectedServer.SecretKeys.Max(p => p.Key) + 1 : 0, new SecretKey()
                    {
                        FriendlyName = Loc.Get("Settings.Account.Keys.NewKeyName"),
                    });
                    _serverConfigurationManager.Save();
                }

                ImGui.SameLine();
                if (_uiShared.IconTextButton(FontAwesomeIcon.Plus, Loc.Get("Settings.Account.Register")))
                {
                    _registrationInProgress = true;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var reply = await _registerService.RegisterAccount(CancellationToken.None).ConfigureAwait(false);
                            if (!reply.Success)
                            {
                                _logger.LogWarning("Registration failed: {err}", reply.ErrorMessage);
                                _registrationMessage = reply.ErrorMessage;
                                if (_registrationMessage.IsNullOrEmpty())
                                    _registrationMessage = Loc.Get("Settings.Account.Register.Error");
                                return;
                            }
                            _registrationMessage = Loc.Get("Settings.Account.Register.Success");
                            _registrationSuccess = true;
                            selectedServer.SecretKeys.Add(selectedServer.SecretKeys.Any() ? selectedServer.SecretKeys.Max(p => p.Key) + 1 : 0, new SecretKey()
                            {
                                FriendlyName = reply.UID + $" (registered {DateTime.Now:yyyy-MM-dd})",
                                Key = reply.SecretKey
                            });
                            _serverConfigurationManager.Save();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Registration failed");
                            _registrationSuccess = false;
                            _registrationMessage = Loc.Get("Settings.Account.Register.Error");
                        }
                        finally
                        {
                            _registrationInProgress = false;
                        }
                    }, CancellationToken.None);
                }
                if (_registrationInProgress)
                {
                    ImGui.TextUnformatted(Loc.Get("Settings.Account.Register.Sending"));
                }
                else if (!_registrationMessage.IsNullOrEmpty())
                {
                    if (!_registrationSuccess)
                        ImGui.TextColored(ImGuiColors.DalamudYellow, _registrationMessage);
                    else
                        ImGui.TextWrapped(_registrationMessage);
                }

                ImGuiHelpers.ScaledDummy(new Vector2(5, 5));
                ImGui.Separator();
                ImGuiHelpers.ScaledDummy(new Vector2(5, 5));

                if (_uiShared.IconTextButton(FontAwesomeIcon.FileExport, Loc.Get("Settings.Account.Keys.Export")))
                {
                    _uiShared.FileDialogManager.SaveFileDialog(Loc.Get("Settings.Account.Keys.Export.Dialog"), ".json",
                        "umbra-keys.json", ".json", (success, path) =>
                    {
                        if (!success) return;
                        var exportData = selectedServer.SecretKeys.Values.Select(k => new { k.FriendlyName, k.Key }).ToList();
                        File.WriteAllText(path, JsonSerializer.Serialize(exportData, new JsonSerializerOptions { WriteIndented = true }));
                    });
                }

                ImGui.SameLine();
                if (_uiShared.IconTextButton(FontAwesomeIcon.FileImport, Loc.Get("Settings.Account.Keys.Import")))
                {
                    _uiShared.FileDialogManager.OpenFileDialog(Loc.Get("Settings.Account.Keys.Import.Dialog"), ".json",
                        (success, paths) =>
                    {
                        if (!success) return;
                        if (paths.FirstOrDefault() is not { } path) return;
                        try
                        {
                            var json = File.ReadAllText(path);
                            var parsed = JsonSerializer.Deserialize<List<SecretKey>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            if (parsed == null || parsed.Count == 0)
                            {
                                _importResults = [(Loc.Get("Settings.Account.Keys.Import.InvalidFile"), false, "")];
                                _importResultPopupShown = true;
                                return;
                            }
                            _importResults = [];
                            foreach (var key in parsed)
                            {
                                if (string.IsNullOrWhiteSpace(key.Key))
                                {
                                    _importResults.Add((key.FriendlyName, false, Loc.Get("Settings.Account.Keys.Import.EmptyKey")));
                                    continue;
                                }
                                if (selectedServer.SecretKeys.Values.Any(k => string.Equals(k.Key, key.Key, StringComparison.Ordinal)))
                                {
                                    _importResults.Add((key.FriendlyName, false, Loc.Get("Settings.Account.Keys.Import.AlreadyExists")));
                                    continue;
                                }
                                var nextIdx = selectedServer.SecretKeys.Any() ? selectedServer.SecretKeys.Max(p => p.Key) + 1 : 0;
                                selectedServer.SecretKeys.Add(nextIdx, new SecretKey { FriendlyName = key.FriendlyName, Key = key.Key });
                                _importResults.Add((key.FriendlyName, true, Loc.Get("Settings.Account.Keys.Import.Imported")));
                            }
                            _serverConfigurationManager.Save();
                            _importResultPopupShown = true;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to import secret keys");
                            _importResults = [(Loc.Get("Settings.Account.Keys.Import.InvalidFile"), false, "")];
                            _importResultPopupShown = true;
                        }
                    }, 1);
                }

                if (_importResultPopupShown)
                    ImGui.OpenPopup("###importResultPopup");

                if (ImGui.BeginPopupModal(Loc.Get("Settings.Account.Keys.Import.Result") + "###importResultPopup", ref _importResultPopupShown, UiSharedService.PopupWindowFlags))
                {
                    foreach (var (name, imported, reason) in _importResults)
                    {
                        var color = imported ? ImGuiColors.HealerGreen : ImGuiColors.DalamudYellow;
                        ImGui.TextColored(color, imported ? "\uF00C" : "\uF00D");
                        ImGui.SameLine();
                        if (!string.IsNullOrEmpty(reason))
                            ImGui.TextUnformatted($"{name} — {reason}");
                        else
                            ImGui.TextUnformatted(name);
                    }

                    ImGui.Separator();
                    ImGui.Spacing();
                    if (ImGui.Button("OK", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
                        _importResultPopupShown = false;

                    UiSharedService.SetScaledWindowSize(350);
                    ImGui.EndPopup();
                }

                if (_apiController.ServerAlive)
                {
                    ImGuiHelpers.ScaledDummy(new Vector2(5, 5));
                    ImGui.Separator();
                    ImGuiHelpers.ScaledDummy(new Vector2(5, 5));

                    if (ImGui.Button(Loc.Get("Settings.Account.DeleteAccount")))
                    {
                        _deleteAccountPopupModalShown = true;
                        ImGui.OpenPopup("###deleteAccountPopup");
                    }

                    _uiShared.DrawHelpText(Loc.Get("Settings.Account.DeleteAccount.Help"));

                    if (ImGui.BeginPopupModal(Loc.Get("Settings.Account.DeleteAccount.Confirm") + "###deleteAccountPopup", ref _deleteAccountPopupModalShown, UiSharedService.PopupWindowFlags))
                    {
                        UiSharedService.TextWrapped(Loc.Get("Settings.Account.DeleteAccount.Warning1"));
                        UiSharedService.TextWrapped(Loc.Get("Settings.Account.DeleteAccount.Warning2"));
                        ImGui.TextUnformatted(Loc.Get("Settings.Account.DeleteAccount.ConfirmQuestion"));
                        ImGui.Separator();
                        ImGui.Spacing();

                        var buttonSize = (ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X -
                                          ImGui.GetStyle().ItemSpacing.X) / 2;

                        if (ImGui.Button(Loc.Get("Settings.Account.DeleteAccount"), new Vector2(buttonSize, 0)))
                        {
                            _ = Task.Run(_apiController.UserDelete);
                            _deleteAccountPopupModalShown = false;
                            Mediator.Publish(new SwitchToIntroUiMessage());
                        }

                        ImGui.SameLine();

                        if (ImGui.Button(Loc.Get("Common.Cancel") + "##cancelDelete", new Vector2(buttonSize, 0)))
                        {
                            _deleteAccountPopupModalShown = false;
                        }

                        UiSharedService.SetScaledWindowSize(325);
                        ImGui.EndPopup();
                    }
                }

            }
    }

    /// Bloc "Ashfall Connect" en fin de la section Compte. Affichage conditionnel :
    ///   - Connect désactivé côté serveur → bouton "Générer" qui renverra 503
    ///   - Personnage non lié → bouton "Générer un code de lien"
    ///   - Personnage lié → état "Compte lié · niveau X"
    private void DrawAshfallConnectSection()
    {
        if (_ashfallConnect == null) return;
        // Palette Ashfall (cohérente avec la web app Connect) :
        var ember = new Vector4(0.831f, 0.384f, 0.165f, 1f);
        var emberBright = new Vector4(0.941f, 0.565f, 0.259f, 1f);
        var gold = new Vector4(0.831f, 0.686f, 0.416f, 1f);
        var emberFaint = new Vector4(0.831f, 0.384f, 0.165f, 0.06f);
        var emberBorder = new Vector4(0.831f, 0.384f, 0.165f, 0.45f);

        LoadAshfallStatusIfNeeded();

        var isLinked = _ashfallStatus?.Linked == true;

        using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.ChildBg, emberFaint))
        using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Border, emberBorder))
        using (Dalamud.Interface.Utility.Raii.ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale))
        using (Dalamud.Interface.Utility.Raii.ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
        using (Dalamud.Interface.Utility.Raii.ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12, 8)))
        {
            using (var child = Dalamud.Interface.Utility.Raii.ImRaii.Child("##ashfall-connect-section", new Vector2(-1, 68), border: true, flags: ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
            {
                if (!child.Success) return;

                // Header : picto + nom (gold) sur la 1re ligne, à gauche
                using (Dalamud.Interface.Utility.Raii.ImRaii.PushFont(Dalamud.Interface.UiBuilder.IconFont))
                using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Text, gold))
                    ImGui.Text(Dalamud.Interface.FontAwesomeIcon.Gem.ToIconString());
                ImGui.SameLine();
                using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Text, gold))
                    ImGui.Text("Ashfall Connect");
                ImGui.SameLine();
                if (isLinked)
                {
                    using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.29f, 0.87f, 0.51f, 1f)))
                        ImGui.Text("· lié");
                }
                else
                {
                    ImGui.TextDisabled("(optionnel)");
                }

                // À droite : statut "Vérifié" si lié, sinon bouton "Générer"
                var avail = ImGui.GetContentRegionAvail().X;
                if (isLinked)
                {
                    var levelLabel = _ashfallStatus?.Level switch
                    {
                        "gold" => "Or",
                        "silver" => "Argent",
                        "bronze" => "Bronze",
                        _ => "Vérifié",
                    };
                    var rightText = $"◆  Niveau {levelLabel}";
                    var rightSize = ImGui.CalcTextSize(rightText);
                    const float syncBtnW = 140f;
                    const float gap = 12f;
                    var syncX = ImGui.GetCursorPosX() + avail - syncBtnW;
                    var rightX = syncX - gap - rightSize.X;
                    ImGui.SameLine(rightX);
                    using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Text, gold))
                        ImGui.Text(rightText);
                    ImGui.SameLine(syncX);
                    if (_uiShared.IconTextButton(Dalamud.Interface.FontAwesomeIcon.Sync, "Synchroniser",
                        width: syncBtnW, buttonColor: ember, height: 24f))
                        _ = TriggerAshfallSyncAsync();
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Pousse la liste actuelle des personnages associés à votre clé vers Ashfall Connect.");
                }
                else
                {
                    const float btnW = 170f;
                    const float btnH = 24f;
                    ImGui.SameLine(ImGui.GetCursorPosX() + avail - btnW);
                    using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Button, ember))
                    using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.ButtonHovered, emberBright))
                    using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.ButtonActive, ember))
                    using (Dalamud.Interface.Utility.Raii.ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, UiSharedService.RadiusControl * ImGuiHelpers.GlobalScale))
                    {
                        if (ImGui.Button("Générer un code de lien", new Vector2(btnW, btnH)))
                        {
                            Mediator.Publish(new UmbraSync.Services.Mediator.UiToggleMessage(typeof(AshfallLinkCodeUi)));
                            // Force un refetch dans 5s pour que la section réagisse à la liaison.
                            _ashfallStatusFetchedAt = DateTime.UtcNow - AshfallStatusTtl + TimeSpan.FromSeconds(5);
                        }
                    }
                }

                // Description discrète en sous-ligne
                if (isLinked)
                    ImGui.TextDisabled("Ce personnage est rattaché à votre compte Ashfall. Gérez vos identités sur Ashfall Connect.");
                else
                    ImGui.TextDisabled("Liez ce personnage à votre compte Ashfall pour gérer vos identités depuis Ashfall Connect.");
            }
        }
        ImGui.Spacing();
    }

    private void DrawCustomIdSection()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UiSharedService.AccentColor;
        var padding = new Vector2(12f, 8f) * scale;
        float height = (padding.Y * 2f) + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.Y + ImGui.GetTextLineHeight() + scale;

        using (ImRaii.PushColor(ImGuiCol.ChildBg, accent with { W = 0.07f }).Push(ImGuiCol.Border, accent with { W = 0.45f }))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, UiSharedService.RadiusCard * scale)
                   .Push(ImGuiStyleVar.ChildBorderSize, scale)
                   .Push(ImGuiStyleVar.WindowPadding, padding))
        using (var card = ImRaii.Child("##custom-id-section", new Vector2(-1f, height), true,
                   ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (card)
            {
                ImGui.AlignTextToFramePadding();
                _uiShared.IconText(FontAwesomeIcon.Tag, accent);
                ImGui.SameLine();
                ImGui.TextColored(accent, Loc.Get("Settings.Account.CustomId.Title"));
                ImGui.SameLine();
                var displayName = _apiController.DisplayName;
                if (string.IsNullOrEmpty(displayName) || string.Equals(displayName, _apiController.UID, StringComparison.Ordinal))
                    ImGui.TextDisabled("· " + Loc.Get("Settings.Account.CustomId.None"));
                else
                    ImGui.TextUnformatted("· " + displayName);

                string label = Loc.Get("EditProfile.SetCustomId.Button");
                float buttonWidth = _uiShared.GetIconTextButtonSize(FontAwesomeIcon.Pen, label);
                ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - buttonWidth));
                if (_uiShared.IconTextButton(FontAwesomeIcon.Pen, label))
                {
                    _vanityInput = string.Empty;
                    _vanityModalOpen = true;
                    ImGui.OpenPopup(Loc.Get("EditProfile.SetCustomId.Title"));
                }
                UiSharedService.AttachToolTip(Loc.Get("EditProfile.SetCustomId.Tooltip"));

                ImGui.TextDisabled(Loc.Get("Settings.Account.CustomId.Desc"));
                DrawVanityPopup();
            }
        }
        ImGui.Spacing();
    }

    private void DrawVanityPopup()
    {
        if (_vanityModalOpen && ImGui.BeginPopupModal(Loc.Get("EditProfile.SetCustomId.Title"), ref _vanityModalOpen, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextWrapped(Loc.Get("EditProfile.SetCustomId.FormatHint"));
            ImGuiHelpers.ScaledDummy(new Vector2(0f, 5f));

            ImGui.SetNextItemWidth(400 * ImGuiHelpers.GlobalScale);
            ImGui.InputTextWithHint("##customId", Loc.Get("EditProfile.SetCustomId.Placeholder"), ref _vanityInput, 64);

            ImGuiHelpers.ScaledDummy(new Vector2(0f, 5f));
            UiSharedService.ColorTextWrapped(Loc.Get("EditProfile.SetCustomId.ReconnectWarning"), ImGuiColors.DalamudYellow);

            ImGuiHelpers.ScaledDummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));
            if (ImGui.Button(Loc.Get("EditProfile.SetCustomId.Confirm")))
            {
                _ = SubmitVanityAsync(_vanityInput);
            }
            ImGui.SameLine();
            if (ImGui.Button(Loc.Get("Common.Cancel")))
            {
                _vanityModalOpen = false;
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private async Task SubmitVanityAsync(string input)
    {
        try
        {
            await _apiController.UserSetAlias(string.IsNullOrWhiteSpace(input) ? null : input).ConfigureAwait(false);
            Mediator.Publish(new NotificationMessage(Loc.Get("EditProfile.SetCustomId.SentTitle"), Loc.Get("EditProfile.SetCustomId.SentBody"),
                UmbraSync.MareConfiguration.Models.NotificationType.Success));
        }
        catch (Exception ex)
        {
            var fullMessage = ex.InnerException?.Message ?? ex.Message;
            var errorBody = fullMessage.Contains("DbUpdateException", StringComparison.OrdinalIgnoreCase)
                ? Loc.Get("EditProfile.SetCustomId.ErrorAlreadyTaken")
                : Loc.Get("EditProfile.SetCustomId.ErrorBody");
            Mediator.Publish(new NotificationMessage(Loc.Get("EditProfile.SetCustomId.ErrorTitle"), errorBody,
                UmbraSync.MareConfiguration.Models.NotificationType.Error));
        }
        finally
        {
            _vanityModalOpen = false;
        }
    }

    private void LoadAshfallStatusIfNeeded()
    {
        if (_ashfallConnect == null || _ashfallStatusLoading) return;
        if ((DateTime.UtcNow - _ashfallStatusFetchedAt) < AshfallStatusTtl) return;
        _ashfallStatusLoading = true;
        _ = Task.Run(async () =>
        {
            try
            {
                _ashfallStatus = await _ashfallConnect.GetMyStatusAsync(CancellationToken.None).ConfigureAwait(false);
                _ashfallStatusFetchedAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Ashfall: échec du fetch du status, fallback silencieux");
            }
            finally
            {
                _ashfallStatusLoading = false;
            }
        });
    }

    private async Task TriggerAshfallSyncAsync()
    {
        if (_ashfallConnect == null) return;
        try
        {
            var result = await _ashfallConnect.SyncCharactersAsync(CancellationToken.None).ConfigureAwait(false);
            switch (result)
            {
                case AshfallConnectService.SyncResult.Synced:
                    Mediator.Publish(new NotificationMessage(
                        "Ashfall Connect", "Personnages synchronisés.",
                        NotificationType.Success, TimeSpan.FromSeconds(3)));
                    break;
                case AshfallConnectService.SyncResult.NotLinked:
                    Mediator.Publish(new NotificationMessage(
                        "Ashfall Connect", "Ce personnage n'est pas (encore) lié à un compte Ashfall.",
                        NotificationType.Warning, TimeSpan.FromSeconds(4)));
                    break;
                default:
                    Mediator.Publish(new NotificationMessage(
                        "Ashfall Connect", "Échec de la synchronisation. Réessayez plus tard.",
                        NotificationType.Error, TimeSpan.FromSeconds(4)));
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ashfall: échec du sync manuel");
        }
    }

    private string _uidToAddForIgnore = string.Empty;
    private int _selectedEntry = -1;

    private string _uidToAddForIgnoreBlacklist = string.Empty;
    private int _selectedEntryBlacklist = -1;

    private int _selectedBc7OverrideEntry = -1;
    private string _bc7PairSearch = string.Empty;

    private void DrawSettingsContent()
    {

        float sidebarWidth = SettingsSidebarWidth * ImGuiHelpers.GlobalScale;

        ImGui.BeginChild("settings-sidebar", new Vector2(sidebarWidth, 0), false, ImGuiWindowFlags.NoScrollbar);
        DrawSettingsSidebar();
        ImGui.EndChild();
        ImGui.SameLine();
        float separatorHeight = ImGui.GetContentRegionAvail().Y;
        float separatorX = ImGui.GetCursorPosX();
        float separatorY = ImGui.GetCursorPosY();
        var drawList = ImGui.GetWindowDrawList();
        var separatorStart = ImGui.GetCursorScreenPos();
        var separatorEnd = new Vector2(separatorStart.X, separatorStart.Y + separatorHeight);
        var separatorColor = UiSharedService.AccentColor with { W = 0.6f };
        drawList.AddLine(separatorStart, separatorEnd, ImGui.GetColorU32(separatorColor), 1f * ImGuiHelpers.GlobalScale);
        ImGui.SetCursorPos(new Vector2(separatorX + 6f * ImGuiHelpers.GlobalScale, separatorY));
        ImGui.BeginChild("settings-content", Vector2.Zero, false);
        if (_settingsSearch.Length > 0)
        {
            DrawSettingsSearchResults();
        }
        else
        {
            DrawSettingsBreadcrumb();
            switch (_activeSettingsTab)
            {
                case 0: DrawGeneral(); break;
                case 1: DrawPerformance(); break;
                case 2: DrawFileStorageSettings(); break;
                case 3: DrawCurrentTransfers(); break;
                case 4: DrawAutoDetect(); break;
                case 5: DrawChatConfig(); break;
                case 6:
                    ImGui.BeginDisabled(_registrationInProgress);
                    DrawServerConfiguration();
                    ImGui.EndDisabled();
                    break;
                case 7: DrawPrivacy(); break;
                case 8: DrawModules(); break;
                case 9: DrawAdvanced(); break;
                case 10: DrawAbout(); break;
            }
        }
        UiSharedService.EndSectionCard();
        ImGui.EndChild();
    }

    private void DrawSettingsBreadcrumb()
    {
        var section = Loc.Get(SettingsLabelKeys[_activeSettingsTab]).ToUpperInvariant();
        ImGui.TextColored(UiSharedService.ThemeNavText,
            $"{Loc.Get("Settings.Breadcrumb.Root").ToUpperInvariant()}  ›  {section}");
        ImGuiHelpers.ScaledDummy(2f);
    }

    private void DrawSettingsSearchResults()
    {
        var results = SettingsCatalog.Search(_settingsSearch).Where(r => IsSectionAvailable(r.Section)).ToList();

        ImGui.TextColored(UiSharedService.ThemeNavText, Loc.Get("Settings.Search.Results", results.Count));
        ImGuiHelpers.ScaledDummy(4f);

        if (results.Count == 0)
        {
            ImGui.TextWrapped(Loc.Get("Settings.Search.Empty"));
            return;
        }

        var availWidth = ImGui.GetContentRegionAvail().X;
        for (var i = 0; i < results.Count; i++)
        {
            var entry = results[i];
            var cursor = ImGui.GetCursorScreenPos();

            if (ImGui.InvisibleButton($"##search_hit{i}", new Vector2(availWidth, ImGui.GetTextLineHeightWithSpacing() * 2f)))
            {
                _activeSettingsTab = entry.Section;
                _settingsSearch = string.Empty;
            }

            var hovered = ImGui.IsItemHovered();
            var dl = ImGui.GetWindowDrawList();
            var max = cursor + new Vector2(availWidth, ImGui.GetTextLineHeightWithSpacing() * 2f);
            dl.AddRectFilled(cursor, max,
                ImGui.GetColorU32(hovered ? UiSharedService.ThemeButtonHovered : UiSharedService.ThemeHeaderBg),
                UiSharedService.RadiusCard * ImGuiHelpers.GlobalScale);

            var pad = 6f * ImGuiHelpers.GlobalScale;
            DrawHighlightedLabel(dl, cursor + new Vector2(pad, pad * 0.5f), entry.Label, _settingsSearch);
            dl.AddText(cursor + new Vector2(pad, pad * 0.5f + ImGui.GetTextLineHeight()),
                ImGui.GetColorU32(UiSharedService.ThemeNavText),
                Loc.Get(SettingsLabelKeys[entry.Section]).ToUpperInvariant());

            ImGuiHelpers.ScaledDummy(2f);
        }
    }

    private static void DrawHighlightedLabel(ImDrawListPtr dl, Vector2 pos, string label, string query)
    {
        var textColor = ImGui.GetColorU32(ImGuiCol.Text);
        var index = SettingsCatalog.IndexOf(label, query.Trim(), out var length);
        if (index < 0 || length <= 0)
        {
            dl.AddText(pos, textColor, label);
            return;
        }

        var before = label[..index];
        var match = label.Substring(index, length);
        var after = label[(index + length)..];

        var x = pos.X;
        if (before.Length > 0)
        {
            dl.AddText(new Vector2(x, pos.Y), textColor, before);
            x += ImGui.CalcTextSize(before).X;
        }

        var matchSize = ImGui.CalcTextSize(match);
        dl.AddRectFilled(
            new Vector2(x, pos.Y),
            new Vector2(x + matchSize.X, pos.Y + matchSize.Y),
            ImGui.GetColorU32(UiSharedService.AccentColor with { W = 0.35f }),
            2f * ImGuiHelpers.GlobalScale);
        dl.AddText(new Vector2(x, pos.Y), textColor, match);
        x += matchSize.X;

        if (after.Length > 0)
            dl.AddText(new Vector2(x, pos.Y), textColor, after);
    }

    private void DrawSettingsSearchBox()
    {
        ImGuiHelpers.ScaledDummy(4f);

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        var buffer = _settingsSearch;
        if (ImGui.InputTextWithHint("##settings_search", Loc.Get("Settings.Search.Hint"), ref buffer, 64))
            _settingsSearch = buffer;

        if (_settingsSearch.Length > 0)
        {
            if (ImGui.IsItemHovered())
                UiSharedService.AttachToolTip(Loc.Get("Settings.Search.Clear"));

            if (ImGui.IsKeyPressed(ImGuiKey.Escape))
                _settingsSearch = string.Empty;
        }

        ImGuiHelpers.ScaledDummy(2f);
    }

    private void DrawModules()
    {
        _lastTab = "Modules";
        DrawSectionHeader(8);

        var config = _modulesConfigService.Current;
        bool reloadRequired = ModuleCatalog.All.Any(m => config.IsEnabled(m.Id) != _moduleRegistry.IsEnabled(m.Id));
        if (reloadRequired)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.Modules.ReloadRequired"), ImGuiColors.DalamudYellow);
            ImGuiHelpers.ScaledDummy(4f);
        }

        UiSharedService.DrawSectionCard(Loc.Get("Settings.Modules.Presets.Title"), FontAwesomeIcon.LayerGroup, () =>
        {
            UiSharedService.TextWrapped(Loc.Get("Settings.Modules.Intro"));
            ImGuiHelpers.ScaledDummy(4f);
            string fullLabel = Loc.Get("Settings.Modules.Preset.Full");
            string legacyLabel = Loc.Get("Settings.Modules.Preset.Legacy");
            float presetsWidth = CapsuleButton.MeasureWidth(fullLabel, FontAwesomeIcon.CheckDouble)
                + ImGui.GetStyle().ItemSpacing.X
                + CapsuleButton.MeasureWidth(legacyLabel, FontAwesomeIcon.History);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, ImGui.GetContentRegionAvail().X - presetsWidth));
            if (CapsuleButton.Draw(fullLabel, FontAwesomeIcon.CheckDouble))
            {
                config.ApplyPreset(true);
                _modulesConfigService.Save();
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Modules.Preset.Full.Help"));
            ImGui.SameLine();
            if (CapsuleButton.Draw(legacyLabel, FontAwesomeIcon.History))
            {
                config.ApplyPreset(false);
                _modulesConfigService.Save();
            }
            UiSharedService.AttachToolTip(Loc.Get("Settings.Modules.Preset.Legacy.Help"));
        });

        foreach (var module in ModuleCatalog.All)
        {
            UiSharedService.DrawSectionCard(Loc.Get(module.TitleKey), module.Icon, () =>
            {
                bool enabled = config.IsEnabled(module.Id);
                if (ToggleSwitch.Draw("##module" + module.Id, ref enabled))
                {
                    config.Set(module.Id, enabled);
                    _modulesConfigService.Save();
                }
                ImGui.SameLine();
                bool active = _moduleRegistry.IsEnabled(module.Id);
                var stateKey = (active, enabled) switch
                {
                    (true, true) => "Settings.Modules.State.Active",
                    (false, false) => "Settings.Modules.State.Inactive",
                    (false, true) => "Settings.Modules.State.PendingOn",
                    (true, false) => "Settings.Modules.State.PendingOff",
                };
                Vector4 stateColor;
                if (active != enabled) stateColor = ImGuiColors.DalamudYellow;
                else if (active) stateColor = ImGuiColors.HealerGreen;
                else stateColor = ImGuiColors.DalamudGrey;
                UiSharedService.ColorText(Loc.Get(stateKey), stateColor);
                UiSharedService.TextWrapped(Loc.Get(module.DescriptionKey));
            });
        }
    }

    private void DrawAbout()
    {
        _lastTab = "About";

        var availWidth = ImGui.GetContentRegionAvail().X;

        ImGuiHelpers.ScaledDummy(20f);

        string moonIcon = FontAwesomeIcon.Moon.ToIconString();
        using (_uiShared.IconFont.Push())
        {
            var iconSz = ImGui.CalcTextSize(moonIcon);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - iconSz.X) / 2f);
            using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor))
                ImGui.TextUnformatted(moonIcon);
        }

        ImGuiHelpers.ScaledDummy(8f);

        using (_uiShared.UidFont.Push())
        {
            var titleSz = ImGui.CalcTextSize("UmbraSync");
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - titleSz.X) / 2f);
            using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor))
                ImGui.TextUnformatted("UmbraSync");
        }

        ImGuiHelpers.ScaledDummy(2f);

        string versionLine = $"v{Constants.PluginVersion}  ·  {Loc.Get("Settings.About.ByAuthor")}";
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
        {
            var vSz = ImGui.CalcTextSize(versionLine);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - vSz.X) / 2f);
            ImGui.TextUnformatted(versionLine);
        }

        string buildLine = $"Build : {Constants.PluginBuild}";
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
        {
            var bSz = ImGui.CalcTextSize(buildLine);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - bSz.X) / 2f);
            ImGui.TextUnformatted(buildLine);
        }

        ImGuiHelpers.ScaledDummy(4f);

        string tagline = Loc.Get("Settings.About.Tagline");
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
        {
            var tSz = ImGui.CalcTextSize(tagline);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - tSz.X) / 2f);
            ImGui.TextUnformatted(tagline);
        }

        ImGuiHelpers.ScaledDummy(24f);

        string linksLabel = Loc.Get("Settings.About.Links");
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
        {
            var lSz = ImGui.CalcTextSize(linksLabel);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - lSz.X) / 2f);
            ImGui.TextUnformatted(linksLabel);
        }

        ImGuiHelpers.ScaledDummy(6f);

        float btnSpacing = 8f * ImGuiHelpers.GlobalScale;
        float margin = 20f * ImGuiHelpers.GlobalScale;
        float usableWidth = availWidth - margin * 2f;
        float btnWidth = (usableWidth - btnSpacing * 2f) / 3f;

        ImGui.SetCursorPosX(margin);
        using (ImRaii.PushColor(ImGuiCol.Button, UiSharedService.ThemeButtonBg))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, UiSharedService.ThemeButtonHovered))
        using (ImRaii.PushColor(ImGuiCol.ButtonActive, UiSharedService.ThemeButtonActive))
        {
            if (DrawAboutLinkButton(FontAwesomeIcon.Globe, "Discord", btnWidth))
                Dalamud.Utility.Util.OpenLink(Constants.DiscordUrl);
            ImGui.SameLine(0, btnSpacing);
            if (DrawAboutLinkButton(FontAwesomeIcon.Code, "GitHub", btnWidth))
                Dalamud.Utility.Util.OpenLink(Constants.GitHubUrl);
            ImGui.SameLine(0, btnSpacing);
            if (DrawAboutLinkButton(FontAwesomeIcon.FileAlt, Loc.Get("Settings.About.Changelog"), btnWidth))
                Mediator.Publish(new OpenChangelogUiMessage());
        }

        ImGuiHelpers.ScaledDummy(20f);

        if (_apiController.ServerState is ServerState.Connected)
        {
            string statusText = $"{Loc.Get("Settings.About.Service")} {_serverConfigurationManager.CurrentServer.ServerName}:";
            string availableText = Loc.Get("Settings.About.Available");
            string usersText = _apiController.OnlineUsers.ToString(CultureInfo.InvariantCulture);
            string onlineText = Loc.Get("Settings.About.UsersOnline");
            string fullLine = $"{statusText} {availableText}  ( {usersText}  {onlineText} )";

            var lineSz = ImGui.CalcTextSize(fullLine);
            float lineStartX = (availWidth - lineSz.X) / 2f;
            ImGui.SetCursorPosX(lineStartX);

            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
                ImGui.TextUnformatted($"{statusText} ");
            ImGui.SameLine(0, 0);
            using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor))
                ImGui.TextUnformatted(availableText);
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
                ImGui.TextUnformatted("(");
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor))
                ImGui.TextUnformatted(usersText);
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
                ImGui.TextUnformatted($"{onlineText} )");
        }
        else
        {
            string offlineText = Loc.Get("Settings.About.ServerOffline");
            var offSz = ImGui.CalcTextSize(offlineText);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - offSz.X) / 2f);
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
                ImGui.TextUnformatted(offlineText);
        }

        ImGuiHelpers.ScaledDummy(8f);

        string footer = Loc.Get("Settings.About.Footer");
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
        {
            var fSz = ImGui.CalcTextSize(footer);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - fSz.X) / 2f);
            ImGui.TextUnformatted(footer);
        }

        // Ashfall Codex branding
        ImGuiHelpers.ScaledDummy(16f);

        var sepStart = ImGui.GetCursorScreenPos();
        var sepW = 120f * ImGuiHelpers.GlobalScale;
        var sepX2 = sepStart.X + (availWidth - sepW) / 2f;
        ImGui.GetWindowDrawList().AddLine(
            new Vector2(sepX2, sepStart.Y),
            new Vector2(sepX2 + sepW, sepStart.Y),
            ImGui.GetColorU32(new Vector4(0.831f, 0.686f, 0.416f, 0.12f)), 1f);
        ImGuiHelpers.ScaledDummy(16f);

        var logoSize = 72f * ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - logoSize) / 2f);
        var logoPos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(logoSize, logoSize));
        DrawAshfallCodexLogo(new Vector2(logoPos.X + logoSize / 2f, logoPos.Y + logoSize / 2f), logoSize);

        ImGuiHelpers.ScaledDummy(4f);

        var brandName = "Ashfall Codex";
        var brandSz = ImGui.CalcTextSize(brandName);
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.831f, 0.686f, 0.416f, 0.4f)))
        using (ImRaii.PushColor(ImGuiCol.HeaderHovered, new Vector4(0.831f, 0.384f, 0.165f, 0.2f)))
        using (ImRaii.PushColor(ImGuiCol.HeaderActive, new Vector4(0.831f, 0.384f, 0.165f, 0.3f)))
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - brandSz.X) / 2f);
            if (ImGui.Selectable(brandName, false, ImGuiSelectableFlags.None, brandSz))
                Dalamud.Utility.Util.OpenLink("https://ashfall-codex.dev/");
        }
    }

    private static bool DrawAboutLinkButton(FontAwesomeIcon icon, string label, float width)
    {
        string iconStr = icon.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var iconSz = ImGui.CalcTextSize(iconStr);
        ImGui.PopFont();
        var labelSz = ImGui.CalcTextSize(label);
        float totalW = iconSz.X + 6f * ImGuiHelpers.GlobalScale + labelSz.X;
        float btnH = 30f * ImGuiHelpers.GlobalScale;

        var pos = ImGui.GetCursorScreenPos();
        bool clicked = ImGui.Button($"##{label}Link", new Vector2(width, btnH));

        var dl = ImGui.GetWindowDrawList();
        float startX = pos.X + (width - totalW) / 2f;
        float textY = pos.Y + (btnH - labelSz.Y) / 2f;

        dl.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), new Vector2(startX, pos.Y + (btnH - iconSz.Y) / 2f), ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), iconStr);
        dl.AddText(new Vector2(startX + iconSz.X + 6f * ImGuiHelpers.GlobalScale, textY), ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), label);

        return clicked;
    }

    private static void DrawAshfallCodexLogo(Vector2 center, float size)
    {
        var dl = ImGui.GetWindowDrawList();
        float s = size / 512f;
        float ox = center.X - 256f * s;
        float oy = center.Y - 256f * s;
        double t = ImGui.GetTime();
        float cxVb = 261f, cyVb = 256f;
        var logoCenter = new Vector2(ox + cxVb * s, oy + cyVb * s);
        float glowPulse = 0.5f + 0.3f * MathF.Sin((float)(t * Math.PI * 2.0 / 2.5));
        float haloR = 80f * s;
        for (int ring = 5; ring >= 0; ring--)
        {
            float r = haloR * (1f + ring * 0.5f);
            float a = 0.04f * glowPulse * (1f - ring / 6f);
            dl.AddCircleFilled(logoCenter, r,
                ImGui.GetColorU32(new Vector4(0.831f, 0.384f, 0.165f, a)), 48);
        }

        dl.AddCircle(new Vector2(ox + 256f * s, oy + 256f * s), 241f * s,
            ImGui.GetColorU32(new Vector4(0.831f, 0.686f, 0.416f, 0.25f)), 64, MathF.Max(1.5f, 4.4f * s));
        float bookR = MathF.Max(2f, 11f * s);
        var bookMin = new Vector2(ox + 150f * s, oy + 117f * s);
        var bookMax = new Vector2(ox + 362f * s, oy + 395f * s);
        dl.AddRectFilled(bookMin, bookMax,
            ImGui.GetColorU32(new Vector4(0.075f, 0.075f, 0.082f, 1f)), bookR);
        dl.AddRect(bookMin, bookMax,
            ImGui.GetColorU32(new Vector4(0.831f, 0.686f, 0.416f, 0.85f)), bookR, ImDrawFlags.None, MathF.Max(1.5f, 6.6f * s));

        dl.AddRectFilled(
            new Vector2(ox + 150f * s, oy + 117f * s),
            new Vector2(ox + 176f * s, oy + 395f * s),
            ImGui.GetColorU32(new Vector4(0.102f, 0.102f, 0.118f, 0.7f)), bookR);
        dl.AddLine(
            new Vector2(ox + 176f * s, oy + 125f * s),
            new Vector2(ox + 176f * s, oy + 387f * s),
            ImGui.GetColorU32(new Vector4(0.831f, 0.686f, 0.416f, 0.3f)), MathF.Max(1f, 1.5f * s));

        var d1 = new Vector2(ox + cxVb * s, oy + 212f * s);
        var d2 = new Vector2(ox + 305f * s, oy + cyVb * s);
        var d3 = new Vector2(ox + cxVb * s, oy + 300f * s);
        var d4 = new Vector2(ox + 217f * s, oy + cyVb * s);
        float outerThk = MathF.Max(1.5f, 5.5f * s);
        uint outerCol = ImGui.GetColorU32(new Vector4(0.831f, 0.384f, 0.165f, 0.85f));
        dl.AddLine(d1, d2, outerCol, outerThk);
        dl.AddLine(d2, d3, outerCol, outerThk);
        dl.AddLine(d3, d4, outerCol, outerThk);
        dl.AddLine(d4, d1, outerCol, outerThk);

        var i1 = new Vector2(ox + cxVb * s, oy + 229f * s);
        var i2 = new Vector2(ox + 288f * s, oy + cyVb * s);
        var i3 = new Vector2(ox + cxVb * s, oy + 283f * s);
        var i4 = new Vector2(ox + 234f * s, oy + cyVb * s);
        float innerThk = MathF.Max(1.2f, 3.7f * s);
        uint innerCol = ImGui.GetColorU32(new Vector4(0.941f, 0.565f, 0.259f, 0.65f));
        dl.AddLine(i1, i2, innerCol, innerThk);
        dl.AddLine(i2, i3, innerCol, innerThk);
        dl.AddLine(i3, i4, innerCol, innerThk);
        dl.AddLine(i4, i1, innerCol, innerThk);

        float emberR = MathF.Max(2f, 11f * s);
        for (int g = 3; g >= 0; g--)
        {
            float r = emberR * (1f + g * 0.8f);
            float a = 0.12f * glowPulse * (1f - g / 4f);
            dl.AddCircleFilled(logoCenter, r,
                ImGui.GetColorU32(new Vector4(0.941f, 0.565f, 0.259f, a)), 32);
        }
        dl.AddCircleFilled(logoCenter, emberR,
            ImGui.GetColorU32(new Vector4(0.941f, 0.565f, 0.259f, 0.5f + 0.35f * glowPulse)), 32);

        float cThk = MathF.Max(1.2f, 2.9f * s);
        uint cCol = ImGui.GetColorU32(new Vector4(0.831f, 0.686f, 0.416f, 0.4f));
        dl.AddLine(new Vector2(ox + 187f * s, oy + 128f * s), new Vector2(ox + 187f * s, oy + 146f * s), cCol, cThk);
        dl.AddLine(new Vector2(ox + 187f * s, oy + 146f * s), new Vector2(ox + 206f * s, oy + 146f * s), cCol, cThk);
        dl.AddLine(new Vector2(ox + 342f * s, oy + 128f * s), new Vector2(ox + 342f * s, oy + 146f * s), cCol, cThk);
        dl.AddLine(new Vector2(ox + 342f * s, oy + 146f * s), new Vector2(ox + 324f * s, oy + 146f * s), cCol, cThk);
        dl.AddLine(new Vector2(ox + 187f * s, oy + 383f * s), new Vector2(ox + 187f * s, oy + 365f * s), cCol, cThk);
        dl.AddLine(new Vector2(ox + 187f * s, oy + 365f * s), new Vector2(ox + 206f * s, oy + 365f * s), cCol, cThk);
        dl.AddLine(new Vector2(ox + 342f * s, oy + 383f * s), new Vector2(ox + 342f * s, oy + 365f * s), cCol, cThk);
        dl.AddLine(new Vector2(ox + 342f * s, oy + 365f * s), new Vector2(ox + 324f * s, oy + 365f * s), cCol, cThk);
    }

    private void DrawSectionHeader(int tabIndex)
    {
        var icon = SettingsIcons[tabIndex];
        var title = Loc.Get(SettingsLabelKeys[tabIndex]);
        var description = Loc.Get(SettingsDescriptionKeys[tabIndex]);
        var availWidth = ImGui.GetContentRegionAvail().X;

        ImGuiHelpers.ScaledDummy(6f);

        // Icon — large, centered
        string iconStr = icon.ToIconString();
        using (_uiShared.IconFont.Push())
        {
            var iconSz = ImGui.CalcTextSize(iconStr);
            float scale = 1.6f;
            var scaledSz = iconSz * scale;
            var pos = ImGui.GetCursorScreenPos();
            float iconX = pos.X + (availWidth - scaledSz.X) / 2f;
            float iconY = pos.Y;
            ImGui.Dummy(new Vector2(0, scaledSz.Y));
            var dl = ImGui.GetWindowDrawList();
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize() * scale, new Vector2(iconX, iconY), ImGui.GetColorU32(UiSharedService.AccentColor), iconStr);
        }

        ImGuiHelpers.ScaledDummy(4f);

        // Title — accent color, body font size, centered
        var titleSz = ImGui.CalcTextSize(title);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - titleSz.X) / 2f);
        ImGui.TextColored(UiSharedService.AccentColor, title);

        ImGuiHelpers.ScaledDummy(2f);

        // Description — gray, centered
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey3))
        {
            var descSz = ImGui.CalcTextSize(description);
            if (descSz.X <= availWidth)
            {
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth - descSz.X) / 2f);
                ImGui.TextUnformatted(description);
            }
            else
            {
                float margin = availWidth * 0.05f;
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + margin);
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + availWidth - margin * 2f);
                ImGui.TextWrapped(description);
                ImGui.PopTextWrapPos();
            }
        }

        ImGuiHelpers.ScaledDummy(6f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(4f);
    }

    // L'onglet Chat ne contient que des réglages des modules RP et Chat+ : sans eux, il n'a rien à montrer.
    private bool IsSectionAvailable(int section)
        => section != 5 || _moduleRegistry.IsEnabled(ModuleId.Rp) || _moduleRegistry.IsEnabled(ModuleId.ChatPlus);

    private void DrawSettingsSidebar()
    {
        DrawSettingsSearchBox();

        if (!IsSectionAvailable(_activeSettingsTab)) _activeSettingsTab = 0;
        var entries = new List<SideRailEntry>(SettingsLabelKeys.Length);
        for (int i = 0; i < SettingsLabelKeys.Length; i++)
        {
            if (IsSectionAvailable(i))
                entries.Add(new SideRailEntry(i, Loc.Get(SettingsLabelKeys[i]), SettingsIcons[i]));
        }

        _settingsRail.Draw(entries, ref _activeSettingsTab, collapsed: false,
            _activeSettingsTab == PrivacySettingsTab ? UiSharedService.ThemePrivacyAccent : null);
    }

    // Pastille d'état en tête de la carte : ce que les autres voient, en un coup d'œil.
    private (string Key, Vector4 Color, FontAwesomeIcon Icon) ResolveAutoDetectStatus(bool enabled, bool suppressed)
    {
        if (!enabled) return ("Settings.AutoDetect.Status.Off", ImGuiColors.DalamudGrey, FontAwesomeIcon.EyeSlash);
        if (suppressed) return ("Settings.AutoDetect.Status.Suppressed", ImGuiColors.DalamudOrange, FontAwesomeIcon.PauseCircle);
        return _nearbyDiscoveryService?.Visibility switch
        {
            NearbyVisibility.HiddenAfk => ("Settings.AutoDetect.Status.HiddenAfk", ImGuiColors.DalamudYellow, FontAwesomeIcon.Moon),
            NearbyVisibility.HiddenNotRoleplaying => ("Settings.AutoDetect.Status.HiddenNotRoleplaying", ImGuiColors.DalamudYellow, FontAwesomeIcon.TheaterMasks),
            _ => ("Settings.AutoDetect.Status.Visible", ImGuiColors.HealerGreen, FontAwesomeIcon.Eye),
        };
    }

    private void DrawAutoDetectStatus(bool enabled, bool suppressed)
    {
        var (key, color, icon) = ResolveAutoDetectStatus(enabled, suppressed);

        var scale = ImGuiHelpers.GlobalScale;
        var label = Loc.Get(key);
        var pad = new Vector2(10f, 4f) * scale;
        float gap = 7f * scale;
        var iconText = icon.ToIconString();
        Vector2 iconSize;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            iconSize = ImGui.CalcTextSize(iconText);
        var labelSize = ImGui.CalcTextSize(label);
        float height = MathF.Max(iconSize.Y, labelSize.Y) + pad.Y * 2f;
        var size = new Vector2(pad.X * 2f + iconSize.X + gap + labelSize.X, height);

        var min = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(min, min + size, ImGui.GetColorU32(color with { W = 0.14f }), height / 2f);
        dl.AddRect(min, min + size, ImGui.GetColorU32(color with { W = 0.45f }), height / 2f, ImDrawFlags.None, scale);
        using (ImRaii.PushFont(UiBuilder.IconFont))
            dl.AddText(min + new Vector2(pad.X, (height - iconSize.Y) / 2f), ImGui.GetColorU32(color), iconText);
        dl.AddText(min + new Vector2(pad.X + iconSize.X + gap, (height - labelSize.Y) / 2f), ImGui.GetColorU32(color), label);
        ImGui.Dummy(size);
        if (suppressed && enabled)
            UiSharedService.AttachToolTip(Loc.Get("Settings.AutoDetect.SuppressedTooltip"));
    }

    private static void DrawSettingsSubgroupLabel(FontAwesomeIcon icon, string title)
    {
        ImGuiHelpers.ScaledDummy(2f);
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextColored(UiSharedService.ThemeTextAccent, icon.ToIconString());
        ImGui.SameLine(0f, 6f * ImGuiHelpers.GlobalScale);
        UiSharedService.ColorText(title.ToUpper(Loc.CurrentCulture), UiSharedService.ThemeTextAccent);
    }

    private void DrawAutoDetect()
    {
        _lastTab = "AutoDetect";
        DrawSectionHeader(4);

        bool isAutoDetectSuppressed = _autoDetectSuppressionService?.IsSuppressed ?? false;
        if (_moduleRegistry.IsEnabled(ModuleId.Discovery))
        {
            UiSharedService.BeginSectionCard(Loc.Get("Settings.AutoDetect.Discovery.Title"), FontAwesomeIcon.BroadcastTower);
            bool enableDiscovery = _configService.Current.EnableAutoDetectDiscovery;

            DrawAutoDetectStatus(enableDiscovery, isAutoDetectSuppressed);
            ImGuiHelpers.ScaledDummy(4f);

            using (ImRaii.Disabled(isAutoDetectSuppressed))
            {
                if (ToggleSwitch.Draw(Loc.Get("Settings.AutoDetect.Enable"), ref enableDiscovery))
                {
                    _configService.Current.EnableAutoDetectDiscovery = enableDiscovery;
                    _configService.Save();

                    // notify services of toggle
                    Mediator.Publish(new NearbyDetectionToggled(enableDiscovery));

                    // if Nearby is turned OFF, force Allow Pair Requests OFF as well
                    if (!enableDiscovery && _configService.Current.AllowAutoDetectPairRequests)
                    {
                        _configService.Current.AllowAutoDetectPairRequests = false;
                        _configService.Save();
                        Mediator.Publish(new AllowPairRequestsToggled(false));
                    }

                    // toast + chat notification
                    var title = Loc.Get("Notification.NearbyDetection.Title");
                    var body = enableDiscovery ? Loc.Get("Notification.NearbyDetection.Enabled") : Loc.Get("Notification.NearbyDetection.Disabled");
                    Mediator.Publish(new DualNotificationMessage(title, body, NotificationType.Info, TimeSpan.FromSeconds(4)));
                }
                if (isAutoDetectSuppressed && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    UiSharedService.AttachToolTip(Loc.Get("Settings.AutoDetect.SuppressedTooltip"));
                }
            }

            var subgroupIndent = 14f * ImGuiHelpers.GlobalScale;
            using (ImRaii.Disabled(isAutoDetectSuppressed || !enableDiscovery))
            {
                DrawSettingsSubgroupLabel(FontAwesomeIcon.Eye, Loc.Get("Settings.AutoDetect.Group.Visibility"));
                ImGui.Indent(subgroupIndent);
                bool publishWhenAfk = _configService.Current.AutoDetectPublishWhenAfk;
                if (ToggleSwitch.Draw(Loc.Get("Settings.AutoDetect.PublishWhenAfk"), ref publishWhenAfk))
                {
                    _configService.Current.AutoDetectPublishWhenAfk = publishWhenAfk;
                    _configService.Save();
                }
                _uiShared.DrawHelpText(Loc.Get("Settings.AutoDetect.PublishWhenAfkHelp"));

                bool publishWhenNotRoleplaying = _configService.Current.AutoDetectPublishWhenNotRoleplaying;
                if (ToggleSwitch.Draw(Loc.Get("Settings.AutoDetect.PublishWhenNotRoleplaying"), ref publishWhenNotRoleplaying))
                {
                    _configService.Current.AutoDetectPublishWhenNotRoleplaying = publishWhenNotRoleplaying;
                    _configService.Save();
                }
                _uiShared.DrawHelpText(Loc.Get("Settings.AutoDetect.PublishWhenNotRoleplayingHelp"));
                ImGui.Unindent(subgroupIndent);

                ImGuiHelpers.ScaledDummy(4f);
                DrawSettingsSubgroupLabel(FontAwesomeIcon.Envelope, Loc.Get("Settings.AutoDetect.Group.Invites"));
                ImGui.Indent(subgroupIndent);
                bool allowRequests = _configService.Current.AllowAutoDetectPairRequests;
                if (ToggleSwitch.Draw(Loc.Get("Settings.AutoDetect.AllowInvites"), ref allowRequests))
                {
                    _configService.Current.AllowAutoDetectPairRequests = allowRequests;
                    _configService.Save();

                    // notify services of toggle
                    Mediator.Publish(new AllowPairRequestsToggled(allowRequests));

                    // user-facing info toast
                    Mediator.Publish(new NotificationMessage(
                        "AutoDetect",
                        allowRequests ? Loc.Get("Settings.AutoDetect.InvitesEnabled") : Loc.Get("Settings.AutoDetect.InvitesDisabled"),
                        NotificationType.Info,
                        default));
                }
                if (isAutoDetectSuppressed && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    UiSharedService.AttachToolTip(Loc.Get("Settings.AutoDetect.SuppressedTooltip"));
                }
                ImGui.Unindent(subgroupIndent);
            }

            ImGui.Indent(subgroupIndent);
            bool allowUidRequests = _configService.Current.AllowUidPairRequests;
            if (ToggleSwitch.Draw(Loc.Get("Settings.AutoDetect.AllowUidInvites"), ref allowUidRequests))
            {
                _configService.Current.AllowUidPairRequests = allowUidRequests;
                _configService.Save();
                _ = PushUidRequestsSettingAsync(allowUidRequests);
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.AutoDetect.AllowUidInvitesHelp"));

            bool canReceiveRequests = allowUidRequests || enableDiscovery && _configService.Current.AllowAutoDetectPairRequests;
            using (ImRaii.Disabled(!canReceiveRequests))
            {
                bool useInteractivePopup = _configService.Current.UseInteractivePairRequestPopup;
                if (ToggleSwitch.Draw(Loc.Get("Settings.AutoDetect.UseInteractivePopup"), ref useInteractivePopup))
                {
                    _configService.Current.UseInteractivePairRequestPopup = useInteractivePopup;
                    _configService.Save();
                }
                _uiShared.DrawHelpText(Loc.Get("Settings.AutoDetect.UseInteractivePopupHelp"));
            }
            ImGui.Unindent(subgroupIndent);

            // --- Section Anti-spam ---
            UiSharedService.BeginSectionCard(Loc.Get("Settings.AutoDetect.AntiSpam.Header"), FontAwesomeIcon.ShieldAlt);

            using (ImRaii.Disabled(!canReceiveRequests))
            {
                int[] cooldownOptions = [0, 1, 5, 10, 20, 30, 60];
                string[] cooldownLabels =
                [
                    Loc.Get("Settings.AutoDetect.DeclineCooldown.Disabled"),
                    "1 min", "5 min", "10 min", "20 min", "30 min", "1h"
                ];
                int currentCooldown = _configService.Current.AutoDetectDeclineCooldownMinutes;
                int selectedIndex = Array.IndexOf(cooldownOptions, currentCooldown);
                if (selectedIndex < 0) selectedIndex = 3; // fallback 10 min

                ImGui.SetNextItemWidth(120 * ImGuiHelpers.GlobalScale);
                if (UiSharedService.Combo(Loc.Get("Settings.AutoDetect.DeclineCooldown"), ref selectedIndex, cooldownLabels, cooldownLabels.Length))
                {
                    _configService.Current.AutoDetectDeclineCooldownMinutes = cooldownOptions[selectedIndex];
                    _configService.Save();
                }
                _uiShared.DrawHelpText(Loc.Get("Settings.AutoDetect.DeclineCooldown.Help"));
            }

            ImGuiHelpers.ScaledDummy(3f);

            // Blacklist — joueurs bloqués
            var blockedUids = _configService.Current.AutoDetectBlockedUids;
            if (ImGui.TreeNode(string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.AutoDetect.BlockedPlayers"), blockedUids.Count) + "###blockedPlayers"))
            {
                if (blockedUids.Count == 0)
                {
                    ImGui.TextDisabled(Loc.Get("Settings.AutoDetect.BlockedPlayers.Empty"));
                }
                else
                {
                    string? uidToRemove = null;
                    foreach (var blockedUid in blockedUids)
                    {
                        using var id = ImRaii.PushId(blockedUid);
                        if (CapsuleButton.DrawInline(Loc.Get("Settings.AutoDetect.BlockedPlayers.Unblock"), FontAwesomeIcon.Undo)) uidToRemove = blockedUid;
                        ImGui.SameLine();
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextUnformatted(blockedUid);
                    }
                    if (uidToRemove != null) _nearbyPendingService?.Unblock(uidToRemove);
                }
                ImGui.TreePop();
            }
        }

        UiSharedService.BeginSectionCard(Loc.Get("Settings.AutoDetect.Slots.Title"), FontAwesomeIcon.MapMarkerAlt);
        var enableSlotNotifications = _configService.Current.EnableSlotNotifications;
        if (ToggleSwitch.Draw(Loc.Get("Settings.AutoDetect.EnableSlotNotifications"), ref enableSlotNotifications))
        {
            _configService.Current.EnableSlotNotifications = enableSlotNotifications;
            _configService.Save();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.AutoDetect.EnableSlotNotificationsHelp"));

        if (_moduleRegistry.IsEnabled(ModuleId.Rp))
        {
            var enableEstablishmentProximity = _establishmentConfigService.Current.EnableProximityNotifications;
            if (ToggleSwitch.Draw(Loc.Get("Settings.AutoDetect.EnableEstablishmentProximity"), ref enableEstablishmentProximity))
            {
                _establishmentConfigService.Current.EnableProximityNotifications = enableEstablishmentProximity;
                _establishmentConfigService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.AutoDetect.EnableEstablishmentProximityHelp"));

            var establishmentConfig = _establishmentConfigService.Current;
            var enableEventReminders = establishmentConfig.EnableEventReminders;
            if (ToggleSwitch.Draw(Loc.Get("Settings.Establishment.EventReminders"), ref enableEventReminders))
            {
                establishmentConfig.EnableEventReminders = enableEventReminders;
                _establishmentConfigService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Establishment.EventRemindersHelp"));

            using (ImRaii.Disabled(!enableEventReminders))
            using (ImRaii.PushIndent(20f * ImGuiHelpers.GlobalScale, false))
            {
                var minutesBefore = establishmentConfig.EventReminderMinutesBefore;
                ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
                if (ImGui.SliderInt(Loc.Get("Settings.Establishment.ReminderMinutes"), ref minutesBefore, 0, 60, "%d min"))
                {
                    establishmentConfig.EventReminderMinutesBefore = Math.Clamp(minutesBefore, 0, 60);
                    _establishmentConfigService.Save();
                }
                _uiShared.DrawHelpText(Loc.Get("Settings.Establishment.ReminderMinutesHelp"));

                var notifyOnStart = establishmentConfig.NotifyOnEventStart;
                if (ToggleSwitch.Draw(Loc.Get("Settings.Establishment.NotifyOnStart"), ref notifyOnStart))
                {
                    establishmentConfig.NotifyOnEventStart = notifyOnStart;
                    _establishmentConfigService.Save();
                }
            }
        }
        

        if (isAutoDetectSuppressed)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Settings.AutoDetect.LockedInInstance"), ImGuiColors.DalamudYellow);
        }
    }

    private void DrawDtrStyleCombo()
    {
        var styleIndex = _configService.Current.DtrStyle;
        string previewText = styleIndex == 0 ? DtrDefaultPreviewText : DtrEntry.RenderDtrStyle(styleIndex, "123");

        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        bool comboOpen = UiSharedService.BeginCombo("Server Info Bar style", previewText);

        if (comboOpen)
        {
            for (int i = 0; i < DtrEntry.NumStyles; i++)
            {
                string label = i == 0 ? DtrDefaultPreviewText : DtrEntry.RenderDtrStyle(i, "123");
                bool isSelected = i == styleIndex;
                if (ImGui.Selectable(label, isSelected))
                {
                    _configService.Current.DtrStyle = i;
                    _configService.Save();
                }

                if (isSelected)
                {
                    ImGui.SetItemDefaultFocus();
                }

            }

            UiSharedService.EndCombo();
        }

    }

    private void UiSharedService_GposeEnd()
    {
        IsOpen = _wasOpen;
    }

    private void UiSharedService_GposeStart()
    {
        _wasOpen = IsOpen;
        IsOpen = false;
    }

    private void DrawTypingSettings()
    {
        var typingEnabled = _configService.Current.TypingIndicatorEnabled;
        var typingIndicatorNameplates = _configService.Current.TypingIndicatorShowOnNameplates;
        var typingIndicatorPartyList = _configService.Current.TypingIndicatorShowOnPartyList;
        var typingShowSelf = _configService.Current.TypingIndicatorShowSelf;

        if (ToggleSwitch.Draw(Loc.Get("Settings.Typing.EnableSystem"), ref typingEnabled))
        {
            _configService.Current.TypingIndicatorEnabled = typingEnabled;
            _configService.Save();
            _chatTypingDetectionService?.SoftRestart();
        }
        _uiShared.DrawHelpText(Loc.Get("Settings.Typing.EnableSystemHelp"));

        using (ImRaii.Disabled(!typingEnabled))
        {
            if (ToggleSwitch.Draw(Loc.Get("Settings.Typing.ShowOnNameplates"), ref typingIndicatorNameplates))
            {
                _configService.Current.TypingIndicatorShowOnNameplates = typingIndicatorNameplates;
                _configService.Save();
            }
            _uiShared.DrawHelpText(Loc.Get("Settings.Typing.ShowOnNameplatesHelp"));

            if (typingIndicatorNameplates)
            {
                using var indentTyping = ImRaii.PushIndent();
                var bubbleSize = _configService.Current.TypingIndicatorBubbleSize;
                ImGui.SetNextItemWidth(MathF.Min(140 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
                TypingIndicatorBubbleSize? selectedBubbleSize = _uiShared.DrawCombo($"{Loc.Get("Settings.Typing.BubbleSize")}##typingBubbleSize",
                    Enum.GetValues<TypingIndicatorBubbleSize>(),
                    size => size switch
                    {
                        TypingIndicatorBubbleSize.Small => Loc.Get("Settings.Typing.BubbleSizeSmall"),
                        TypingIndicatorBubbleSize.Medium => Loc.Get("Settings.Typing.BubbleSizeMedium"),
                        TypingIndicatorBubbleSize.Large => Loc.Get("Settings.Typing.BubbleSizeLarge"),
                        _ => size.ToString()
                    },
                    null,
                    bubbleSize);

                if (selectedBubbleSize.HasValue && selectedBubbleSize.Value != bubbleSize)
                {
                    _configService.Current.TypingIndicatorBubbleSize = selectedBubbleSize.Value;
                    _configService.Save();
                }

                if (ToggleSwitch.Draw(Loc.Get("Settings.Typing.LogPartyList"), ref typingIndicatorPartyList))
                {
                    _configService.Current.TypingIndicatorShowOnPartyList = typingIndicatorPartyList;
                    _configService.Save();
                }
                _uiShared.DrawHelpText(Loc.Get("Settings.Typing.LogPartyListHelp"));

                if (ToggleSwitch.Draw(Loc.Get("Settings.Typing.ShowSelf"), ref typingShowSelf))
                {
                    _configService.Current.TypingIndicatorShowSelf = typingShowSelf;
                    _configService.Save();
                }
                _uiShared.DrawHelpText(Loc.Get("Settings.Typing.ShowSelfHelp"));
            }
        }
    }

}