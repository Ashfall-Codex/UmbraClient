using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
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

    protected override bool HasSameContent(ContentUpdate shown, ContentUpdate current) => shown.IsSameContent(current) && string.Equals(shown.Problem, current.Problem, StringComparison.Ordinal);

    protected override PromptBannerContent Describe(ContentUpdate prompt)
        => new(IconOf(prompt.Kind), ContentUpdateService.TitleOf(prompt), ContentUpdateService.DetailOf(prompt), string.Empty);

    protected override float MeasureBody(ContentUpdate prompt)
        => prompt.PublishAnyway == null ? 0f : ImGui.CalcTextSize(HousingGroundService.DetailOf(prompt.Problem), false, PromptBanner.ContentWidth).Y;

    protected override PromptAnswer DrawBody(ContentUpdate prompt)
    {
        if (prompt.PublishAnyway == null) return PromptAnswer.None;
        ImGui.SetCursorScreenPos(PromptBanner.BodyTopLeft());
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + PromptBanner.ContentWidth);
        using var color = ImRaii.PushColor(ImGuiCol.Text, UiSharedService.ThemeNavText);
        ImGui.TextUnformatted(HousingGroundService.DetailOf(prompt.Problem));
        return PromptAnswer.None;
    }

    protected override PromptButton[] ButtonsOf(ContentUpdate prompt)
    {
        if (prompt.PublishAnyway != null) return PromptButtons.ForOffer(Loc.Get("Places.Ui.Ground.PublishAnyway"), FontAwesomeIcon.ExclamationTriangle);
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
