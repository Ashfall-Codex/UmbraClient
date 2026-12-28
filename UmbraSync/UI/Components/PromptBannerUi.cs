using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;

namespace UmbraSync.UI.Components;

public abstract class PromptBannerUi<T> : WindowMediatorSubscriberBase where T : class
{
    private const float FadeInSeconds = 0.18f;
    private const float FadeOutSeconds = 0.25f;

    private readonly BannerSlots _slots;
    private readonly BannerLane _lane;
    private readonly float _lifetimeSeconds;
    private T? _shown;
    private float _opacity;
    private float _visibleFor;
    private int _shownCount;

    protected PromptBannerUi(ILogger logger, MareMediator mediator, string name, BannerSlots slots, BannerLane lane, float lifetimeSeconds,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, name, performanceCollectorService)
    {
        _slots = slots;
        _lane = lane;
        _lifetimeSeconds = lifetimeSeconds;

        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        ForceMainWindow = true;
        IsOpen = true;
        Flags |= ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollWithMouse;
    }

    protected abstract bool IsBlocked { get; }

    protected virtual bool IsBeingEdited => false;

    protected abstract T? FindCurrent();

    protected abstract bool HasSameContent(T shown, T current);

    protected abstract PromptBannerContent Describe(T prompt);

    protected abstract PromptButton[] ButtonsOf(T prompt);

    protected abstract void Answer(T prompt, PromptAnswer answer);

    protected abstract void Expire(T prompt);

    protected virtual float MeasureBody(T prompt) => 0f;

    protected virtual PromptAnswer DrawBody(T prompt) => PromptAnswer.None;

    protected static bool IsPlayerBusy(DalamudUtilService dalamudUtil)
        => !dalamudUtil.IsLoggedIn || dalamudUtil.IsInCombat || dalamudUtil.IsInGpose || dalamudUtil.IsInCutscene || dalamudUtil.IsZoning;

    public override bool DrawConditions()
    {
        bool isBlocked = IsBlocked;
        if (isBlocked) _opacity = 0f;
        bool isPending = FindCurrent() != null;
        if (!isPending && _opacity <= 0f)
        {
            LogHidden();
            _shown = null;
            _visibleFor = 0f;
        }
        return !isBlocked && (isPending || _opacity > 0f);
    }

    public override void PreDraw()
    {
        base.PreDraw();
        var size = PromptBanner.Measure((FindCurrent() ?? _shown) is { } prompt ? MeasureBody(prompt) : 0f);
        var topCenter = PromptBanner.TopCenterOf(_slots, _lane, size.Y);
        ImGui.SetNextWindowPos(new Vector2(MathF.Round(topCenter.X - size.X / 2f), MathF.Round(topCenter.Y)));
        ImGui.SetNextWindowSize(size);
    }

    protected override void DrawInternal()
    {
        float elapsed = ImGui.GetIO().DeltaTime;
        var current = FindCurrent();
        if (current != null)
        {
            if (_shown == null || !HasSameContent(_shown, current))
            {
                LogHidden();
                _logger.LogInformation("Bandeau affiché : {Lane}", _lane);
                _visibleFor = 0f;
                _shownCount++;
            }
            _shown = current;
            _opacity = MathF.Min(1f, _opacity + elapsed / FadeInSeconds);
        }
        else
        {
            _opacity = MathF.Max(0f, _opacity - elapsed / FadeOutSeconds);
            if (_opacity <= 0f)
            {
                LogHidden();
                _shown = null;
            }
        }
        if (_shown is not { } shown) return;

        var answer = DrawPrompt(shown);
        if (current == null) return;
        if (answer is not PromptAnswer.None)
        {
            _logger.LogInformation("Bandeau : {Lane}, réponse {Answer}", _lane, answer);
            Answer(shown, answer);
            return;
        }
        if (IsBeingEdited || ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem)) return;

        _visibleFor += elapsed;
        if (_visibleFor >= _lifetimeSeconds) Expire(shown);
    }

    private void LogHidden()
    {
        if (_shown != null) _logger.LogInformation("Bandeau retiré : {Lane}, après {Seconds:0.0} s", _lane, _visibleFor);
    }

    private PromptAnswer DrawPrompt(T prompt)
    {
        using var alpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, _opacity);
        using var id = ImRaii.PushId(_shownCount);
        var content = Describe(prompt);
        var buttons = ButtonsOf(prompt);
        float buttonsRoom = PromptBanner.ContentWidth - PromptBanner.MeasureFooter(content);
        float buttonsWidth = PromptButtons.Measure(buttons, buttonsRoom);
        var rightTop = PromptBanner.Draw(content, buttonsWidth, _opacity, MeasureBody(prompt) > 0f);
        var bodyAnswer = DrawBody(prompt);
        ImGui.SetCursorScreenPos(rightTop with { X = MathF.Round(rightTop.X - buttonsWidth) });
        var buttonAnswer = PromptButtons.Draw(buttons, buttonsRoom);
        return bodyAnswer is PromptAnswer.None ? buttonAnswer : bodyAnswer;
    }
}
