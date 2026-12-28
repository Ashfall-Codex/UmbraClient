using Dalamud.Interface;
using Microsoft.Extensions.Logging;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.Modules.Housing.UI;

public sealed class ContentUpdateUi : PromptBannerUi<ContentUpdate>
{
    private const float LifetimeSeconds = 60f;

    private readonly ContentUpdateService _updates;
    private readonly DalamudUtilService _dalamudUtil;

    public ContentUpdateUi(ILogger<ContentUpdateUi> logger, MareMediator mediator, ContentUpdateService updates, DalamudUtilService dalamudUtil,
        BannerSlots bannerSlots, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "###UmbraSyncContentUpdate", bannerSlots, BannerLane.Updates, LifetimeSeconds, performanceCollectorService)
    {
        _updates = updates;
        _dalamudUtil = dalamudUtil;
    }

    protected override bool IsBlocked => IsPlayerBusy(_dalamudUtil) || _dalamudUtil.IsInDuty;

    protected override ContentUpdate? FindCurrent() => _updates.Current;

    protected override bool HasSameContent(ContentUpdate shown, ContentUpdate current) => shown.IsSameContent(current);

    protected override PromptBannerContent Describe(ContentUpdate prompt)
        => new(IconOf(prompt.Kind), ContentUpdateService.TitleOf(prompt), ContentUpdateService.DetailOf(prompt), string.Empty);

    protected override PromptButton[] ButtonsOf(ContentUpdate prompt)
    {
        if (prompt.IsOutdated) return PromptButtons.ForOffer(Loc.Get("Arrival.See"), FontAwesomeIcon.Eye);
        return prompt.IsDelegated
            ? PromptButtons.ForOffer(Loc.Get("Places.Ui.CoEdit.Send"), FontAwesomeIcon.PaperPlane)
            : PromptButtons.ForOffer(Loc.Get("Places.Ui.Update"), FontAwesomeIcon.Upload);
    }

    protected override void Answer(ContentUpdate prompt, PromptAnswer answer)
    {
        if (answer is PromptAnswer.Accept) _updates.Accept(prompt);
        else _updates.Dismiss(prompt);
    }

    protected override void Expire(ContentUpdate prompt) => _updates.Dismiss(prompt);

    private static FontAwesomeIcon IconOf(ContentUpdateKind kind) => kind switch
    {
        ContentUpdateKind.Scene => FontAwesomeIcon.Users,
        ContentUpdateKind.CatalogDecor => FontAwesomeIcon.Store,
        _ => FontAwesomeIcon.Cubes,
    };
}
