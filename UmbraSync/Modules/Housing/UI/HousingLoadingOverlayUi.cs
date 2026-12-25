using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Microsoft.Extensions.Logging;
using System.Globalization;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
using UmbraSync.UI.Components;

namespace UmbraSync.Modules.Housing.UI;

/// <summary>
/// Bandeau de chargement d'un lieu : meubles moddés et scène PNJ réunis, du début de la récupération
/// jusqu'à la mise en place du dernier personnage.
/// </summary>
public sealed class HousingLoadingOverlayUi : WindowMediatorSubscriberBase
{
    private const float IndeterminateUpTo = 0.10f;
    private const int CombinedStage = 100;
    private const int KindStageOffset = 10;
    private readonly HousingLoads _loads;
    private readonly HousingShareManager _housingShareManager;
    private readonly HousingLoadSession _session;
    private readonly BannerSlots _bannerSlots;
    private readonly ActivityBanner _banner = new();
    private bool _bannerShowsLoad;
    private BannerLane _lane;

    public HousingLoadingOverlayUi(ILogger<HousingLoadingOverlayUi> logger, MareMediator mediator,
        HousingLoads loads, HousingShareManager housingShareManager, BannerSlots bannerSlots,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, nameof(HousingLoadingOverlayUi), performanceCollectorService)
    {
        _loads = loads;
        _housingShareManager = housingShareManager;
        _bannerSlots = bannerSlots;
        _session = new HousingLoadSession(housingShareManager.Load, loads.Npc, loads.Decor, loads.Stage);

        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        ForceMainWindow = true;
        IsOpen = true;

        Flags |= ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove;

        // Masqué en GPose : la scène y est déjà figée et l'overlay gênerait la prise de vue.
        Mediator.Subscribe<GposeStartMessage>(this, (_) =>
        {
            IsOpen = false;
            _banner.Hide();
            _session.Reset();
        });
        Mediator.Subscribe<GposeEndMessage>(this, (_) => IsOpen = true);
    }

    public override bool DrawConditions()
        => _banner.Opacity > 0f
            || _housingShareManager.IsBusy || _session.IsLoading;

    protected override void DrawInternal()
    {
        try
        {
            float elapsed = ImGui.GetIO().DeltaTime;
            long now = Environment.TickCount64;
            var content = _session.Update(now) is { } view ? Describe(view) : (ActivityBannerContent?)null;
            if (content != null) _bannerShowsLoad = true;
            else if (!_loads.IsHubShown(now) && DescribePublishing() is { } publishing) (content, _bannerShowsLoad) = (publishing, false);
            bool wasShown = _banner.Opacity > 0f;
            _banner.Update(content, elapsed);
            if (_banner.Opacity <= 0f) return;

            if (_bannerShowsLoad) _loads.MarkLoadShown(now);
            var lane = _bannerShowsLoad ? BannerLane.Places : BannerLane.Publishing;
            if (wasShown && lane != _lane) _bannerSlots.Move(_lane, lane, ImGui.GetFrameCount());
            _lane = lane;
            _banner.Draw(ImGui.GetBackgroundDrawList(), PromptBanner.TopCenterOf(_bannerSlots, lane, ActivityBanner.MeasureHeight()));
        }
        catch
        {
            // ignore errors thrown from UI
        }
    }

    private static ActivityBannerContent Describe(HousingLoadView view)
    {
        var (icon, title) = IdentityOf(view);
        var phase = view.Completed ? HousingLoadPhase.Placing : view.State.Phase;
        int stage = view.Combined ? CombinedStage : (int)phase + (int)view.Lead * KindStageOffset;
        return view.Completed
            ? new ActivityBannerContent(FontAwesomeIcon.Check, title, Loc.Get("HousingLoading.Completed"), 1f, stage, Completed: true)
            : new ActivityBannerContent(icon, title, DescribeStep(view.State, view.Lead), view.Fraction, stage);
    }

    private static (FontAwesomeIcon Icon, string Title) IdentityOf(HousingLoadView view)
    {
        if (view.DecorOnly)
            return view.HasStage ? (FontAwesomeIcon.Cubes, Loc.Get("HousingLoading.Decor")) : (FontAwesomeIcon.Users, Loc.Get("DecorNpc.ApplyOverlay.Title"));
        return view.Outdoor
            ? (FontAwesomeIcon.Tree, Loc.Get("CharaDataHub.Nav.Outdoor"))
            : (FontAwesomeIcon.Home, Loc.Get("CharaDataHub.Nav.Indoor"));
    }

    private ActivityBannerContent? DescribePublishing()
    {
        if (!_housingShareManager.IsBusy || _housingShareManager.ProgressStatus is not { Length: > 0 } status) return null;

        float percent = Math.Clamp(_housingShareManager.ProgressPercent, 0f, 1f);
        return percent > 0f
            ? new ActivityBannerContent(FontAwesomeIcon.Couch, Loc.Get("HousingShare.Overlay.Title"), status, percent > IndeterminateUpTo ? percent : null)
            : null;
    }

    private static string DescribeStep(HousingLoadState state, HousingLoadKind kind) => state.Phase switch
    {
        HousingLoadPhase.CheckingFiles when state.Total > 0 => Format("HousingLoading.Checking", state.Done, state.Total),
        HousingLoadPhase.Downloading when state.BytesTotal > 0 => Format("HousingLoading.DownloadingBytes",
            state.Done, state.Total, UiSharedService.ByteToString(Math.Min(state.BytesDone, state.BytesTotal)), UiSharedService.ByteToString(state.BytesTotal)),
        HousingLoadPhase.Downloading when state.Total > 0 => Format("HousingLoading.Downloading", state.Done, state.Total),
        HousingLoadPhase.Placing when kind == HousingLoadKind.Stage => Loc.Get("HousingLoading.Decor.Placing"),
        HousingLoadPhase.Placing => Format(kind == HousingLoadKind.Furniture ? "HousingShare.Overlay.Installing" : "HousingNpc.ApplyOverlay.Progress", state.Done, state.Total),
        _ => Loc.Get(kind is HousingLoadKind.Furniture or HousingLoadKind.Stage ? "HousingShare.Progress.Fetching" : "HousingNpc.ApplyOverlay.Fetching"),
    };

    private static string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, Loc.Get(key), args);
}
