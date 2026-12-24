using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
using UmbraSync.UI.Components;

namespace UmbraSync.Modules.Housing.UI;

public sealed class ArrivalOfferUi : WindowMediatorSubscriberBase
{
    private const float ScreenHeightRatio = 0.6f;
    private const float Width = 420f;
    private const float Padding = 14f;
    private const float IconRadius = 18f;
    private const float IconSpacing = 12f;
    private const float LineSpacing = 5f;
    private const float ButtonSpacing = 4f;
    private const float ButtonGap = 8f;
    private const float FadeInSeconds = 0.18f;
    private const float FadeOutSeconds = 0.25f;
    private const float LifetimeSeconds = 30f;

    private readonly ArrivalOfferService _offers;
    private readonly DecorNpcService _decorNpcs;
    private readonly HousingLoads _loads;
    private readonly DalamudUtilService _dalamudUtil;
    private ArrivalOffer? _shown;
    private float _opacity;
    private float _visibleFor;

    public ArrivalOfferUi(ILogger<ArrivalOfferUi> logger, MareMediator mediator, ArrivalOfferService offers, DecorNpcService decorNpcs,
        HousingLoads loads, DalamudUtilService dalamudUtil, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "###UmbraSyncArrivalOffer", performanceCollectorService)
    {
        _offers = offers;
        _decorNpcs = decorNpcs;
        _loads = loads;
        _dalamudUtil = dalamudUtil;

        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        ForceMainWindow = true;
        IsOpen = true;
        Flags |= ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollWithMouse;
    }

    private bool IsBlocked => _dalamudUtil.IsInCombatOrPerforming || _dalamudUtil.IsInDuty || _dalamudUtil.IsInGpose
        || _dalamudUtil.IsInCutscene || _dalamudUtil.IsZoning || _loads.IsLoadShown(Environment.TickCount64);

    public override bool DrawConditions()
    {
        bool blocked = IsBlocked;
        if (blocked) _opacity = 0f;
        if (_dalamudUtil.IsZoning) _offers.Postpone();
        bool pending = _offers.Current != null;
        if (!pending && _opacity <= 0f)
        {
            _shown = null;
            _visibleFor = 0f;
        }
        return !blocked && (pending || _opacity > 0f);
    }

    public override void PreDraw()
    {
        base.PreDraw();
        var viewport = ImGui.GetMainViewport();
        var size = new Vector2(Width * ImGuiHelpers.GlobalScale, CardHeight());
        ImGui.SetNextWindowPos(new Vector2(MathF.Round(viewport.GetCenter().X - size.X / 2f), MathF.Round(viewport.Pos.Y + viewport.Size.Y * ScreenHeightRatio)));
        ImGui.SetNextWindowSize(size);
    }

    protected override void DrawInternal()
    {
        float elapsed = ImGui.GetIO().DeltaTime;
        var current = _offers.Current;
        if (current != null)
        {
            if (_shown == null || !_shown.HasSameContent(current)) _visibleFor = 0f;
            _shown = current;
            _opacity = MathF.Min(1f, _opacity + elapsed / FadeInSeconds);
        }
        else
        {
            _opacity = MathF.Max(0f, _opacity - elapsed / FadeOutSeconds);
            if (_opacity <= 0f) _shown = null;
        }
        if (_shown is not { } offer) return;

        DrawOffer(offer, current != null);
        if (current == null || ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem)) return;

        _visibleFor += elapsed;
        if (_visibleFor >= LifetimeSeconds) _offers.Expire(offer);
    }

    private static float CardHeight()
        => (Padding * 2f + ButtonSpacing) * ImGuiHelpers.GlobalScale + HeadHeight() + ImGui.GetFrameHeight();

    private static float HeadHeight() => ImGui.GetTextLineHeight() * 2f + LineSpacing * ImGuiHelpers.GlobalScale;

    private void DrawOffer(ArrivalOffer offer, bool interactive)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float padding = Padding * scale;
        float iconRadius = IconRadius * scale;
        var start = ImGui.GetWindowPos();
        var end = start + ImGui.GetWindowSize();
        float right = end.X - padding;

        using var alpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, _opacity);
        var drawList = ImGui.GetWindowDrawList();
        drawList.PushClipRect(start, end, false);
        float rounding = UiSharedService.RadiusWindow * scale;
        var inset = new Vector2(scale / 2f);
        drawList.AddRectFilled(start + inset, end - inset, ImGui.GetColorU32(UiSharedService.WithAlpha(UiSharedService.ThemeCapsule, 0.92f)), rounding);
        drawList.AddRect(start + inset, end - inset, ImGui.GetColorU32(UiSharedService.ThemeCapsuleBorder), rounding, ImDrawFlags.RoundCornersAll, scale);
        ActivityBanner.DrawIcon(drawList, new Vector2(start.X + padding + iconRadius, (start.Y + end.Y) / 2f), iconRadius,
            IconOf(offer), UiSharedService.ThemeAccentSoft, UiSharedService.AccentColor, _opacity);

        float textX = MathF.Round(start.X + padding + iconRadius * 2f + IconSpacing * scale);
        float textY = MathF.Round(start.Y + padding);
        float buttonsTop = MathF.Round(end.Y - padding - ImGui.GetFrameHeight());
        float ownerRight = right - ButtonsWidth(offer) - IconSpacing * scale;
        string title = TitleOf(offer);
        string detail = DetailOf(offer);
        string shownTitle = UiSharedService.TruncateToWidth(title, right - textX);
        string shownDetail = UiSharedService.TruncateToWidth(detail, right - textX);
        string shownOwner = UiSharedService.TruncateToWidth(offer.OwnerName, ownerRight - textX);
        uint detailColor = ImGui.GetColorU32(UiSharedService.ThemeNavText);
        drawList.AddText(new Vector2(textX, textY), ImGui.GetColorU32(UiSharedService.ThemeCapsuleLabel), shownTitle);
        drawList.AddText(new Vector2(textX, MathF.Round(textY + HeadHeight() - ImGui.GetTextLineHeight())), detailColor, shownDetail);
        if (shownOwner.Length > 0)
            drawList.AddText(new Vector2(textX, MathF.Round(buttonsTop + ImGui.GetStyle().FramePadding.Y)), detailColor, shownOwner);
        drawList.PopClipRect();

        bool truncated = shownTitle.Length != title.Length || shownDetail.Length != detail.Length || shownOwner.Length != offer.OwnerName.Length;
        if (truncated && (ImGui.IsMouseHoveringRect(new Vector2(textX, textY), new Vector2(right, buttonsTop))
            || ImGui.IsMouseHoveringRect(new Vector2(textX, buttonsTop), new Vector2(ownerRight, end.Y - padding))))
        {
            using var tooltip = ImRaii.Tooltip();
            using var wrap = ImRaii.TextWrapPos(ImGui.GetFontSize() * 35f);
            ImGui.TextUnformatted(string.Join("\n", new[] { title, detail, offer.OwnerName }.Where(t => t.Length > 0)));
        }

        DrawButtons(offer, new Vector2(right, buttonsTop), interactive);
    }

    private static string AcceptLabel(ArrivalOffer offer) => Loc.Get(offer.IsSingle ? "Places.Ui.Show" : "Arrival.See");

    private static float ButtonsWidth(ArrivalOffer offer)
        => CapsuleButton.MeasureWidth(Loc.Get("Arrival.Later")) + ButtonGap * ImGuiHelpers.GlobalScale + CapsuleButton.MeasureWidth(AcceptLabel(offer));

    private void DrawButtons(ArrivalOffer offer, Vector2 rightTop, bool interactive)
    {
        string accept = AcceptLabel(offer);
        ImGui.SetCursorScreenPos(rightTop with { X = MathF.Round(rightTop.X - ButtonsWidth(offer)) });
        bool dismissed = CapsuleButton.DrawInline(Loc.Get("Arrival.Later"), role: CapsuleButtonRole.Destructive);
        ImGui.SetCursorScreenPos(rightTop with { X = MathF.Round(rightTop.X - CapsuleButton.MeasureWidth(accept)) });
        bool accepted = CapsuleButton.DrawInline(accept, role: CapsuleButtonRole.Confirm);
        if (!interactive) return;
        if (accepted && offer.IsSingle) _decorNpcs.Reveal(offer.NpcSources);
        if (accepted) _offers.Accept(offer);
        else if (dismissed) _offers.Dismiss(offer);
    }

    private static FontAwesomeIcon IconOf(ArrivalOffer offer)
        => offer.FromCatalog ? FontAwesomeIcon.Store : offer.Outdoor ? FontAwesomeIcon.Tree : FontAwesomeIcon.Home;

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
