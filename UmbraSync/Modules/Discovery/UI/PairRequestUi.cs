using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Microsoft.Extensions.Logging;
using UmbraSync.Localization;
using UmbraSync.MareConfiguration;
using UmbraSync.Modules.Discovery.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.Modules.Discovery.UI;

public sealed class PairRequestUi : PromptBannerUi<PairRequest>
{
    private const float LifetimeSeconds = 60f;

    private readonly PairRequestQueue _queue = new();
    private readonly NearbyPendingService _nearbyPending;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly UmbraConfigService _configService;
    private string _requester = string.Empty;

    public PairRequestUi(ILogger<PairRequestUi> logger, MareMediator mediator, NearbyPendingService nearbyPending, DalamudUtilService dalamudUtil,
        UmbraConfigService configService, BannerSlots bannerSlots, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "###UmbraSyncPairRequest", bannerSlots, BannerLane.PairRequests, LifetimeSeconds, performanceCollectorService)
    {
        _nearbyPending = nearbyPending;
        _dalamudUtil = dalamudUtil;
        _configService = configService;
    }

    protected override bool IsBlocked => IsPlayerBusy(_dalamudUtil);

    protected override PairRequest? FindCurrent()
    {
        var waiting = _nearbyPending.Pending.Where(request => !_nearbyPending.IsAccepting(request.Key));
        var current = _queue.FindCurrent(waiting, _nearbyPending.IsListShown(ImGui.GetFrameCount()), Environment.TickCount64);
        if (!_configService.Current.UseInteractivePairRequestPopup) return null;
        if (current is { IsGroup: false }) _requester = _nearbyPending.LabelOf(current.Uid);
        return current;
    }

    protected override bool HasSameContent(PairRequest shown, PairRequest current)
        => string.Equals(shown.Uid, current.Uid, StringComparison.Ordinal) && shown.ReceivedAtUtc == current.ReceivedAtUtc;

    protected override PromptBannerContent Describe(PairRequest prompt) => prompt.IsGroup
        ? new(FontAwesomeIcon.UserPlus, Loc.Get("AutoDetect.Requests.Title", prompt.Count), Loc.Get("AutoDetect.Requests.Body"), string.Empty)
        : new(FontAwesomeIcon.UserPlus, _requester, Loc.Get("AutoDetect.Notification.WantsToPair"), string.Empty);

    protected override void Expire(PairRequest prompt) => _queue.Leave(Environment.TickCount64);

    protected override PromptButton[] ButtonsOf(PairRequest prompt) => prompt.IsGroup
        ? PromptButtons.ForOffer(Loc.Get("AutoDetect.Requests.Open"), FontAwesomeIcon.Envelope)
        : PromptButtons.ForRequest();

    protected override void Answer(PairRequest prompt, PromptAnswer answer)
    {
        _queue.Leave(Environment.TickCount64);
        if (prompt.IsGroup)
        {
            if (answer is PromptAnswer.Accept) Mediator.Publish(new OpenInvitationsMessage());
            return;
        }

        if (answer is PromptAnswer.Accept) _ = Task.Run(() => AcceptAsync(prompt.Uid));
        else if (answer is PromptAnswer.Decline) _nearbyPending.Decline(prompt.Uid);
        else _nearbyPending.Block(prompt.Uid);
    }

    private async Task AcceptAsync(string uid)
    {
        try
        {
            await _nearbyPending.AcceptOrReportAsync(uid).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to accept a pair request");
        }
    }
}
