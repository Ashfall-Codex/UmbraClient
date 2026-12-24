using Dalamud.Interface;
using Microsoft.Extensions.Logging;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
using UmbraSync.UI.Components;

namespace UmbraSync.Modules.Housing.UI;

public sealed class ArrivalOfferUi : PromptBannerUi<ArrivalOffer>
{
    private const float LifetimeSeconds = 30f;

    private readonly ArrivalOfferService _offers;
    private readonly DecorNpcService _decorNpcs;
    private readonly HousingLoads _loads;
    private readonly DalamudUtilService _dalamudUtil;

    public ArrivalOfferUi(ILogger<ArrivalOfferUi> logger, MareMediator mediator, ArrivalOfferService offers, DecorNpcService decorNpcs,
        HousingLoads loads, DalamudUtilService dalamudUtil, BannerSlots bannerSlots, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "###UmbraSyncArrivalOffer", bannerSlots, BannerLane.Places, LifetimeSeconds, performanceCollectorService)
    {
        _offers = offers;
        _decorNpcs = decorNpcs;
        _loads = loads;
        _dalamudUtil = dalamudUtil;
    }

    protected override bool IsBlocked => _dalamudUtil.IsInCombatOrPerforming || _dalamudUtil.IsInDuty || _dalamudUtil.IsInGpose
        || _dalamudUtil.IsInCutscene || _dalamudUtil.IsZoning || _loads.IsLoadShown(Environment.TickCount64);

    public override bool DrawConditions()
    {
        if (_dalamudUtil.IsZoning) _offers.Postpone();
        return base.DrawConditions();
    }

    protected override ArrivalOffer? FindCurrent() => _offers.Current;

    protected override bool HasSameContent(ArrivalOffer shown, ArrivalOffer current) => shown.HasSameContent(current);

    protected override PromptBannerContent Describe(ArrivalOffer prompt) => new(IconOf(prompt), TitleOf(prompt), DetailOf(prompt), prompt.OwnerName);

    protected override void Expire(ArrivalOffer prompt) => _offers.Expire(prompt);

    protected override PromptButton[] ButtonsOf(ArrivalOffer prompt)
        => PromptButtons.ForOffer(Loc.Get(prompt.IsSingle ? "Places.Ui.Show" : "Arrival.See"), FontAwesomeIcon.Eye);

    protected override void Answer(ArrivalOffer prompt, PromptAnswer answer)
    {
        if (answer is not PromptAnswer.Accept)
        {
            _offers.Dismiss(prompt);
            return;
        }
        if (prompt.IsSingle) _decorNpcs.Reveal(prompt.NpcSources);
        _offers.Accept(prompt);
    }

    private static FontAwesomeIcon IconOf(ArrivalOffer offer)
    {
        if (offer.FromCatalog) return FontAwesomeIcon.Store;
        return offer.Outdoor ? FontAwesomeIcon.Tree : FontAwesomeIcon.Home;
    }

    private static string TitleOf(ArrivalOffer offer)
    {
        if (!offer.IsSingle) return offer.FromCatalog ? Loc.Get("Arrival.Decors") : Loc.Get("Arrival.Places", offer.Count);
        string name = NameOrDefault(offer.Names.First());
        return offer.FromCatalog ? name : Loc.Get("Arrival.Place", name);
    }

    private static string DetailOf(ArrivalOffer offer)
    {
        if (!offer.IsSingle) return string.Join(", ", offer.Names.Select(NameOrDefault));
        string content = offer.FromCatalog ? Loc.Get("Arrival.Decor") : string.Join(", ", offer.Elements.Select(e => Loc.Get(ElementKey(e))));
        return offer.Bytes is > 0 and var bytes ? content + " · " + UiSharedService.ByteToString(bytes) : content;
    }

    private static string NameOrDefault(string name) => string.IsNullOrWhiteSpace(name) ? Loc.Get("Places.Ui.Untitled") : name;

    private static string ElementKey(PlaceElement element) => element switch
    {
        PlaceElement.Furniture => "Places.Ui.Furniture.Short",
        PlaceElement.Npc => "Places.Ui.Npc.Short",
        _ => "Places.Ui.Decor.Short",
    };
}
