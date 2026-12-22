using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.Colors;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.PlayerData.Handlers;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;
using UmbraSync.WebAPI.Files;
using UmbraSync.WebAPI.Files.Models;

namespace UmbraSync.UI;

public class DownloadUi : WindowMediatorSubscriberBase
{
    private const int CompactAbove = 10;
    private const int FullBelow = 6;
    private readonly UmbraConfigService _configService;
    private readonly ConcurrentDictionary<GameObjectHandler, ConcurrentDictionary<string, FileDownloadStatus>> _currentDownloads = new();
    private readonly Dictionary<GameObjectHandler, TransferCapsule> _capsules = [];
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly FileUploadManager _fileTransferManager;
    private readonly UiSharedService _uiShared;
    private readonly ConcurrentDictionary<GameObjectHandler, bool> _uploadingPlayers = new();
    private int _capsulesFrame;
    private bool _compactCapsules;

    public DownloadUi(ILogger<DownloadUi> logger, DalamudUtilService dalamudUtilService, UmbraConfigService configService,
        FileUploadManager fileTransferManager,
        MareMediator mediator, UiSharedService uiShared, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, Loc.Get("DownloadUi.WindowTitle") + "###UmbraSyncDownloads", performanceCollectorService)
    {
        _dalamudUtilService = dalamudUtilService;
        _configService = configService;
        _fileTransferManager = fileTransferManager;
        _uiShared = uiShared;

        SizeConstraints = new WindowSizeConstraints()
        {
            MaximumSize = new Vector2(500, 90),
            MinimumSize = new Vector2(500, 90),
        };

        Flags |= ImGuiWindowFlags.NoMove;
        Flags |= ImGuiWindowFlags.NoBackground;
        Flags |= ImGuiWindowFlags.NoInputs;
        Flags |= ImGuiWindowFlags.NoNavFocus;
        Flags |= ImGuiWindowFlags.NoResize;
        Flags |= ImGuiWindowFlags.NoScrollbar;
        Flags |= ImGuiWindowFlags.NoTitleBar;
        Flags |= ImGuiWindowFlags.NoDecoration;
        Flags |= ImGuiWindowFlags.NoFocusOnAppearing;

        DisableWindowSounds = true;

        ForceMainWindow = true;

        IsOpen = true;

        Mediator.Subscribe<DownloadStartedMessage>(this, (msg) => _currentDownloads[msg.DownloadId] = msg.DownloadStatus);
        Mediator.Subscribe<DownloadFinishedMessage>(this, (msg) => _currentDownloads.TryRemove(msg.DownloadId, out _));
        Mediator.Subscribe<GposeStartMessage>(this, (_) => IsOpen = false);
        Mediator.Subscribe<GposeEndMessage>(this, (_) => IsOpen = true);
        Mediator.Subscribe<PlayerUploadingMessage>(this, (msg) =>
        {
            if (msg.IsUploading)
            {
                _uploadingPlayers[msg.Handler] = true;
            }
            else
            {
                _uploadingPlayers.TryRemove(msg.Handler, out _);
            }
        });
    }

    protected override void DrawInternal()
    {
        if (_configService.Current.ShowTransferWindow)
        {
            try
            {
                if (_fileTransferManager.CurrentUploads.Count > 0)
                {
                    var currentUploads = _fileTransferManager.CurrentUploads.ToList();
                    var totalUploads = currentUploads.Count;

                    var doneUploads = currentUploads.Count(c => c.IsTransferred);
                    var totalUploaded = currentUploads.Sum(c => c.Transferred);
                    var totalToUpload = currentUploads.Sum(c => c.Total);

                    UiSharedService.DrawOutlinedFont($"▲", ImGuiColors.DalamudWhite, new Vector4(0, 0, 0, 255), 1);
                    ImGui.SameLine();
                    var xDistance = ImGui.GetCursorPosX();
                    UiSharedService.DrawOutlinedFont(string.Format(CultureInfo.CurrentCulture, Loc.Get("DownloadUi.Uploads.Status"), doneUploads, totalUploads),
                        ImGuiColors.DalamudWhite, new Vector4(0, 0, 0, 255), 1);
                    ImGui.NewLine();
                    ImGui.SameLine(xDistance);
                    UiSharedService.DrawOutlinedFont(
                        $"{UiSharedService.ByteToString(totalUploaded, addSuffix: false)}/{UiSharedService.ByteToString(totalToUpload)}",
                        ImGuiColors.DalamudWhite, new Vector4(0, 0, 0, 255), 1);

                    if (_currentDownloads.Count > 0) ImGui.Separator();
                }
            }
            catch
            {
                // ignore errors thrown from UI
            }

            try
            {
                foreach (var item in _currentDownloads.ToArray())
                {
                    var statusValues = item.Value?.Values.ToArray();
                    if (statusValues == null || statusValues.Length == 0) continue;
                    var dlSlot = statusValues.Count(c => c?.DownloadStatus == DownloadStatus.WaitingForSlot);
                    var dlQueue = statusValues.Count(c => c?.DownloadStatus == DownloadStatus.WaitingForQueue);
                    var dlProg = statusValues.Count(c => c?.DownloadStatus == DownloadStatus.Downloading);
                    var dlDecomp = statusValues.Count(c => c?.DownloadStatus == DownloadStatus.Decompressing);
                    var totalFiles = statusValues.Sum(c => c?.TotalFiles ?? 0);
                    var transferredFiles = statusValues.Sum(c => c?.TransferredFiles ?? 0);
                    var totalBytes = statusValues.Sum(c => c?.TotalBytes ?? 0);
                    var transferredBytes = statusValues.Sum(c => c?.TransferredBytes ?? 0);

                    UiSharedService.DrawOutlinedFont($"▼", ImGuiColors.DalamudWhite, new Vector4(0, 0, 0, 255), 1);
                    ImGui.SameLine();
                    var xDistance = ImGui.GetCursorPosX();
                    UiSharedService.DrawOutlinedFont(
                        string.Format(CultureInfo.CurrentCulture, Loc.Get("DownloadUi.Downloads.Status"), item.Key.Name, dlSlot, dlQueue, dlProg, dlDecomp),
                        ImGuiColors.DalamudWhite, new Vector4(0, 0, 0, 255), 1);
                    ImGui.NewLine();
                    ImGui.SameLine(xDistance);
                    UiSharedService.DrawOutlinedFont(
                        $"{transferredFiles}/{totalFiles} ({UiSharedService.ByteToString(transferredBytes, addSuffix: false)}/{UiSharedService.ByteToString(totalBytes)})",
                        ImGuiColors.DalamudWhite, new Vector4(0, 0, 0, 255), 1);
                }
            }
            catch
            {
                // ignore errors thrown from UI
            }
        }

        if (_configService.Current.ShowTransferBars)
        {
            DrawTransferCapsules();

            if (_configService.Current.ShowUploading)
            {
                foreach (var player in _uploadingPlayers.Keys.ToArray())
                {
                    const int transparency = 100;
                    var screenPos = _dalamudUtilService.WorldToScreen(player.GetGameObject());
                    if (screenPos == Vector2.Zero) continue;

                    try
                    {
                        using var _ = _uiShared.UidFont.Push();
                        var uploadText = Loc.Get("DownloadUi.UploadingLabel");

                        var textSize = ImGui.CalcTextSize(uploadText);

                        var drawList = ImGui.GetBackgroundDrawList();
                        UiSharedService.DrawOutlinedFont(drawList, uploadText,
                            screenPos with { X = screenPos.X - textSize.X / 2f - 1, Y = screenPos.Y - textSize.Y / 2f - 1 },
                            UiSharedService.Color(255, 255, 0, transparency),
                            UiSharedService.Color(0, 0, 0, transparency), 2);
                    }
                    catch
                    {
                        // ignore errors thrown on UI
                    }
                }
            }
        }
    }

    private void DrawTransferCapsules()
    {
        int frame = ImGui.GetFrameCount();
        if (frame - _capsulesFrame > 1) _capsules.Clear();
        _capsulesFrame = frame;

        float elapsed = ImGui.GetIO().DeltaTime;
        var drawList = ImGui.GetBackgroundDrawList();
        var downloads = _currentDownloads.ToArray();
        int people = downloads.Count(d => d.Value is { IsEmpty: false });
        if (people > CompactAbove) _compactCapsules = true;
        else if (people < FullBelow) _compactCapsules = false;

        foreach (var (handler, download) in downloads)
        {
            var statuses = download?.Values.ToArray();
            if (statuses == null || statuses.Length == 0) continue;

            var screenPos = _dalamudUtilService.WorldToScreen(handler.GetGameObject());
            if (screenPos == Vector2.Zero)
            {
                _capsules.Remove(handler);
                continue;
            }

            var transferredBytes = statuses.Sum(c => c?.TransferredBytes ?? 0);
            var totalBytes = Math.Max(statuses.Sum(c => c?.TotalBytes ?? 0), transferredBytes);
            float? fraction = totalBytes == 0 ? null : (float)(transferredBytes / (double)totalBytes);
            var text = _configService.Current.TransferBarsShowText
                ? $"{UiSharedService.ByteToString(transferredBytes, addSuffix: false)}/{UiSharedService.ByteToString(totalBytes)}"
                : string.Empty;

            if (!_capsules.TryGetValue(handler, out var capsule)) _capsules[handler] = capsule = new TransferCapsule();
            capsule.Show(screenPos, fraction, text, _compactCapsules, elapsed);
        }

        foreach (var (handler, capsule) in _capsules.ToArray())
        {
            if (!Array.Exists(downloads, d => ReferenceEquals(d.Key, handler))) capsule.FadeOut(elapsed);
            if (capsule.Opacity <= 0f) _capsules.Remove(handler);
            else capsule.Draw(drawList, _configService.Current.TransferBarsWidth, _configService.Current.TransferBarsHeight);
        }
    }

    public override bool DrawConditions()
    {
        if (_uiShared.EditTrackerPosition) return true;
        if (!_configService.Current.ShowTransferWindow && !_configService.Current.ShowTransferBars) return false;
        if (_currentDownloads.Count == 0 && _capsules.Count == 0 && _fileTransferManager.CurrentUploads.Count == 0 && _uploadingPlayers.Count == 0) return false;
        if (!IsOpen) return false;
        return true;
    }

    public override void PreDraw()
    {
        base.PreDraw();

        if (_uiShared.EditTrackerPosition)
        {
            Flags &= ~ImGuiWindowFlags.NoMove;
            Flags &= ~ImGuiWindowFlags.NoBackground;
            Flags &= ~ImGuiWindowFlags.NoInputs;
            Flags &= ~ImGuiWindowFlags.NoResize;
        }
        else
        {
            Flags |= ImGuiWindowFlags.NoMove;
            Flags |= ImGuiWindowFlags.NoBackground;
            Flags |= ImGuiWindowFlags.NoInputs;
            Flags |= ImGuiWindowFlags.NoResize;
        }

        var maxHeight = ImGui.GetTextLineHeight() * (_configService.Current.ParallelDownloads + 3);
        SizeConstraints = new()
        {
            MinimumSize = new Vector2(300, maxHeight),
            MaximumSize = new Vector2(300, maxHeight),
        };
    }
}