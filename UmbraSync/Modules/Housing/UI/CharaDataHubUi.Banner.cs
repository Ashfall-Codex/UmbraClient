using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private const long HubBannerDelayMs = 400;

    private readonly ActivityBanner _hubBanner = new();
    private HubPage _hubBannerPage;
    private int _hubBannerFrame;
    private HubSuccess? _hubBannerSuccess;
    private long _hubBannerBusySince;

    private void UpdateHubBanner(FontAwesomeIcon icon, string title, string? status, float percent, HubSuccess? success)
    {
        int frame = ImGui.GetFrameCount();
        if (frame - _hubBannerFrame > 1 || _hubBannerPage != _hubPage)
        {
            _hubBanner.Hide();
            _hubBannerPage = _hubPage;
            _hubBannerSuccess = success;
            _hubBannerBusySince = 0;
        }
        _hubBannerFrame = frame;

        long now = Environment.TickCount64;
        if (_housingLoads?.IsLoadShown(now) == true)
        {
            status = null;
            if (success is { IsDisplay: true }) _hubBannerSuccess = success;
        }
        if (status != null) _housingLoads?.MarkHubShown(now);

        _hubBanner.Update(DescribeHubActivity(icon, title, status, percent, success), ImGui.GetIO().DeltaTime);
    }

    private ActivityBannerContent? DescribeHubActivity(FontAwesomeIcon icon, string title, string? status, float percent, HubSuccess? success)
    {
        if (status != null)
        {
            long now = Environment.TickCount64;
            if (_hubBannerBusySince == 0) _hubBannerBusySince = now;
            if (now - _hubBannerBusySince < HubBannerDelayMs) return null;
            return new ActivityBannerContent(icon, title, status.TrimEnd('.'), percent > 0f ? Math.Clamp(percent, 0f, 1f) : null);
        }

        _hubBannerBusySince = 0;
        if (ReferenceEquals(success, _hubBannerSuccess)) return null;
        _hubBannerSuccess = success;
        return success == null
            ? null
            : new ActivityBannerContent(icon, success.Message.TrimEnd('.'), success.Detail.Length > 0 ? success.Detail : title, 1f, Completed: true);
    }

    private void DrawHubBanner()
    {
        _hubBanner.ReserveOverlaySpace();
        DisableDisabled(() => _hubBanner.DrawOverlay("hub-banner"));
    }
}
