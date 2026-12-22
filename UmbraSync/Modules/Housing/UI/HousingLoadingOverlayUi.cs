using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
using UmbraSync.UI.Components;

namespace UmbraSync.Modules.Housing.UI;

/// <summary>
/// Bandeaux de chargement d'un logement : meubles moddés partagés, puis scène PNJ, du début de la
/// récupération jusqu'à la mise en place du dernier personnage.
/// </summary>
public sealed class HousingLoadingOverlayUi : WindowMediatorSubscriberBase
{
    private const float ScreenHeightRatio = 0.6f;
    private const float IndeterminateUpTo = 0.10f;
    private static readonly BannerTexts FurnitureTexts = new(FontAwesomeIcon.Couch, "HousingShare.Overlay.Title",
        "HousingShare.Progress.Fetching", "HousingShare.Overlay.Installing");
    private static readonly BannerTexts NpcTexts = new(FontAwesomeIcon.Users, "HousingNpc.ApplyOverlay.Title",
        "HousingNpc.ApplyOverlay.Fetching", "HousingNpc.ApplyOverlay.Progress");

    private readonly HousingLoadTracker _loadTracker;
    private readonly HousingShareManager _housingShareManager;
    private readonly ActivityBanner _furnitureBanner = new();
    private readonly ActivityBanner _npcBanner = new();

    public HousingLoadingOverlayUi(ILogger<HousingLoadingOverlayUi> logger, MareMediator mediator,
        HousingLoadTracker loadTracker, HousingShareManager housingShareManager,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, nameof(HousingLoadingOverlayUi), performanceCollectorService)
    {
        _loadTracker = loadTracker;
        _housingShareManager = housingShareManager;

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
            _furnitureBanner.Hide();
            _npcBanner.Hide();
        });
        Mediator.Subscribe<GposeEndMessage>(this, (_) => IsOpen = true);
    }

    public override bool DrawConditions()
        => _furnitureBanner.Opacity > 0f || _npcBanner.Opacity > 0f
            || _housingShareManager.IsBusy || _housingShareManager.Load.Current.Phase != HousingLoadPhase.None
            || _loadTracker.Current.Phase != HousingLoadPhase.None;

    protected override void DrawInternal()
    {
        try
        {
            float elapsed = ImGui.GetIO().DeltaTime;
            long now = Environment.TickCount64;
            UpdateBanner(_furnitureBanner, FurnitureTexts, _housingShareManager.Load, now, elapsed, DescribePublishing);
            UpdateBanner(_npcBanner, NpcTexts, _loadTracker, now, elapsed);

            var drawList = ImGui.GetBackgroundDrawList();
            var viewport = ImGui.GetMainViewport();
            var topCenter = new Vector2(viewport.GetCenter().X, viewport.Pos.Y + viewport.Size.Y * ScreenHeightRatio);
            topCenter.Y += _furnitureBanner.Draw(drawList, topCenter);
            _npcBanner.Draw(drawList, topCenter);
        }
        catch
        {
            // ignore errors thrown from UI
        }
    }

    private static void UpdateBanner(ActivityBanner banner, BannerTexts texts, HousingLoadTracker tracker, long now, float elapsed,
        Func<ActivityBannerContent?>? fallback = null)
    {
        var state = tracker.Current;
        ActivityBannerContent? content = null;
        if (state.Phase != HousingLoadPhase.None)
        {
            content = new ActivityBannerContent(IconFor(state, texts), Loc.Get(texts.TitleKey), DescribeStep(state, texts), state.Fraction, (int)state.Phase);
        }
        else if (tracker.Completed.TryConsume(now))
        {
            content = new ActivityBannerContent(FontAwesomeIcon.Check, Loc.Get(texts.TitleKey), Loc.Get("HousingLoading.Completed"), 1f,
                (int)HousingLoadPhase.Placing, Completed: true);
        }

        banner.Update(content ?? fallback?.Invoke(), elapsed);
    }

    private ActivityBannerContent? DescribePublishing()
    {
        if (!_housingShareManager.IsBusy || _housingShareManager.ProgressStatus is not { Length: > 0 } status) return null;

        float percent = Math.Clamp(_housingShareManager.ProgressPercent, 0f, 1f);
        return percent > 0f
            ? new ActivityBannerContent(FurnitureTexts.Icon, Loc.Get(FurnitureTexts.TitleKey), status, percent > IndeterminateUpTo ? percent : null)
            : null;
    }

    private static string DescribeStep(HousingLoadState state, BannerTexts texts) => state.Phase switch
    {
        HousingLoadPhase.CheckingFiles when state.Total > 0 => Format("HousingLoading.Checking", state.Done, state.Total),
        HousingLoadPhase.Downloading when state.BytesTotal > 0 => Format("HousingLoading.DownloadingBytes",
            state.Done, state.Total, UiSharedService.ByteToString(Math.Min(state.BytesDone, state.BytesTotal)), UiSharedService.ByteToString(state.BytesTotal)),
        HousingLoadPhase.Downloading when state.Total > 0 => Format("HousingLoading.Downloading", state.Done, state.Total),
        HousingLoadPhase.Placing => Format(texts.PlacingKey, state.Done, state.Total),
        _ => Loc.Get(texts.FetchingKey),
    };

    private static FontAwesomeIcon IconFor(HousingLoadState state, BannerTexts texts) => state.Phase switch
    {
        HousingLoadPhase.CheckingFiles => FontAwesomeIcon.Search,
        HousingLoadPhase.Downloading => FontAwesomeIcon.Download,
        HousingLoadPhase.Placing => texts.Icon,
        _ => FontAwesomeIcon.CloudDownloadAlt,
    };

    private sealed record BannerTexts(FontAwesomeIcon Icon, string TitleKey, string FetchingKey, string PlacingKey);

    private static string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, Loc.Get(key), args);
}
