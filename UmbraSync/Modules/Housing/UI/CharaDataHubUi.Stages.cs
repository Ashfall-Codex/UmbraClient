using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Stagehand.Api;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Dto.StageShare;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private const float StageFieldWidth = 480f;

    private static readonly TimeSpan StageLocationPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan LocalStagesPollInterval = TimeSpan.FromSeconds(3);

    private PolledUiValue<LocalStageDefinition[]>? _localStagesPoll;
    private volatile Dictionary<string, (string? Path, bool Exists)> _localStagePaths = new(StringComparer.Ordinal);
    private DateTime _stagehandLinkCopiedAt = DateTime.MinValue;
    private string _stageFolderOverride = string.Empty;
    private bool _stageFolderOverrideLoaded;

    private bool HasReadLocalStages => _localStagesPoll is { HasValue: true };

    private LocalStageDefinition[] PollLocalStages(StageShareManager stages)
    {
        if (!stages.IsStagehandAvailable)
        {
            _localStagesPoll = null;
            return [];
        }
        _localStagesPoll ??= new PolledUiValue<LocalStageDefinition[]>(() => LoadLocalStagesAsync(stages), LocalStagesPollInterval, []);
        return _localStagesPoll.Poll(_logger);
    }

    private async Task<LocalStageDefinition[]> LoadLocalStagesAsync(StageShareManager stages)
    {
        var definitions = await stages.GetLocalStagesAsync().ConfigureAwait(false);
        _localStagePaths = await Task.Run(() =>
        {
            var paths = new Dictionary<string, (string? Path, bool Exists)>(StringComparer.Ordinal);
            foreach (var definition in definitions)
            {
                if (string.IsNullOrWhiteSpace(definition.Filename)) continue;
                string? path = stages.ResolveLocalStagePath(definition);
                paths[definition.Filename] = (path, path != null && File.Exists(path));
            }
            return paths;
        }).ConfigureAwait(false);
        return definitions;
    }

    private (string? Path, bool Exists) LocalStagePathOf(LocalStageDefinition stage)
        => !string.IsNullOrWhiteSpace(stage.Filename) && _localStagePaths.TryGetValue(stage.Filename, out var known) ? known : (null, false);

    private void DrawStagehandMissing(StageShareManager manager, string requirement)
    {
        UiSharedService.BeginSectionCard(requirement, FontAwesomeIcon.Cubes);
        UiSharedService.TextWrapped(manager.StagehandUnavailableReason);
        if (!manager.IsStagehandOutdated)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Stages.StagehandRepo.Hint"), ImGuiColors.DalamudGrey);
            ImGuiHelpers.ScaledDummy(2f);
            if (CapsuleButton.Draw(Loc.Get("Stages.StagehandRepo"), FontAwesomeIcon.Copy))
            {
                ImGui.SetClipboardText(Constants.StagehandRepoUrl);
                _stagehandLinkCopiedAt = DateTime.UtcNow;
            }
            bool copied = (DateTime.UtcNow - _stagehandLinkCopiedAt).TotalSeconds < 2;
            UiSharedService.AttachToolTip(copied ? Loc.Get("Stages.StagehandRepo.Copied") : Constants.StagehandRepoUrl);
        }
        UiSharedService.EndSectionCard();
    }

    private void DrawStageRow(StageShareManager stages, Guid id, string name, bool visible, bool applied, string? origin)
    {
        using var pushId = ImRaii.PushId(id.ToString("N"));
        float scale = ImGuiHelpers.GlobalScale;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        string label = visible ? Loc.Get("DecorCatalog.Hide") : Loc.Get("DecorCatalog.DisplayHere");
        string shownOrigin = string.Join(" · ", new[] { visible ? Loc.Get("Stages.Row.Displayed") : null, origin }.Where(part => !string.IsNullOrEmpty(part)));
        string fullName = string.IsNullOrEmpty(name) ? id.ToString("D", CultureInfo.InvariantCulture) : name;

        var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, CapsuleButton.MeasureWidth(label), out float limit, ImGui.GetFrameHeight());
        float nameWidth = MathF.Max(80f * scale, limit - ImGui.GetCursorPosX() - ImGui.CalcTextSize(shownOrigin).X - spacing);
        string shownName = UiSharedService.TruncateToWidth(fullName, nameWidth);
        if (visible)
            UiSharedService.ColorText(shownName, UiSharedService.AccentColor);
        else
            ImGui.TextUnformatted(shownName);
        if (shownName.Length != fullName.Length)
            UiSharedService.AttachToolTip(fullName);

        ImGui.SameLine();
        UiSharedService.ColorText(UiSharedService.TruncateToWidth(shownOrigin, MathF.Max(40f * scale, limit - ImGui.GetCursorPosX())), ImGuiColors.DalamudGrey);

        ImGui.SameLine();
        ImGui.SetCursorPos(pos);
        using (ImRaii.Disabled(stages.IsBusy))
        {
            if (CapsuleButton.DrawInline(label))
            {
                if (!visible) _arrivalOffers?.Supersede(id, PlaceElement.Decor);
                if (visible) _ = stages.HideStageAsync(id);
                else if (applied) _ = stages.ShowAppliedAsync(id);
                else _ = stages.ShowStageAsync(id);
            }
        }
        string showTooltip = stages.ShowsSeveral ? "Stages.Show.Several" : "Stages.Show";
        UiSharedService.AttachToolTip(Loc.Get(visible ? "Stages.Hide" : showTooltip));
    }

    private void DrawAppliedStageRows(StageShareManager stages, bool catalogOnly)
    {
        foreach (var stage in stages.AppliedStages)
        {
            bool fromCatalog = stage.Source == StageShareManager.AppliedStageSource.Catalog;
            if (catalogOnly && !fromCatalog) continue;
            string origin = FormatPairLabel(stage.OwnerUid);
            if (!fromCatalog) origin = Loc.Get("Stages.Origin.Share") + " · " + origin;
            else if (catalogOnly) origin = Loc.Get("DecorCatalog.AppliedOrigin") + " · " + origin;
            DrawStageRow(stages, stage.ShareId, stage.StageName, stage.Visible, true, origin);
            if (stage.Visible) DrawShownNpcsRow(stage.ShareId);
        }
    }

    private void DrawShownNpcsRow(Guid shareId)
    {
        var service = _decorNpcService;
        if (service == null) return;
        var state = service.StateOf(shareId);
        if (!state.HasNpcs) return;

        using var pushId = ImRaii.PushId("npcs" + shareId.ToString("N"));
        using var indent = ImRaii.PushIndent();
        bool canShow = state.Status == DecorNpcStatus.Hidden;
        bool canHide = !state.Previewed && state.Status is DecorNpcStatus.Loading or DecorNpcStatus.Shown or DecorNpcStatus.Partial
            or DecorNpcStatus.LimitReached or DecorNpcStatus.Failed;
        var (text, tooltip, color) = WithCrowdWarning(DescribeShownNpcs(state), state.Placed, canHide);
        if (!canShow && !canHide)
        {
            UiSharedService.ColorTextWrapped(text, color);
            if (tooltip != null) UiSharedService.AttachToolTip(tooltip);
            return;
        }

        string label = canShow ? Loc.Get("DecorNpc.Show") : Loc.Get("DecorNpc.Hide");
        var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, CapsuleButton.MeasureWidth(label), out float limit, ImGui.GetFrameHeight());
        string shownText = UiSharedService.TruncateToWidth(text, MathF.Max(80f * ImGuiHelpers.GlobalScale, limit - ImGui.GetCursorPosX()));
        UiSharedService.ColorText(shownText, color);
        if (tooltip != null)
            UiSharedService.AttachToolTip(shownText.Length != text.Length ? text + "\n" + tooltip : tooltip);
        else if (shownText.Length != text.Length)
            UiSharedService.AttachToolTip(text);

        ImGui.SameLine();
        ImGui.SetCursorPos(pos);
        if (CapsuleButton.DrawInline(label)) service.SetHidden(shareId, canHide);
    }

    private static (string Text, string? Tooltip, Vector4 Color) DescribeShownNpcs(DecorNpcState state)
    {
        switch (state.Status)
        {
            case DecorNpcStatus.Loading:
                return (Loc.Get("DecorNpc.State.Loading"), null, ImGuiColors.DalamudGrey);
            case DecorNpcStatus.Shown:
                return (Loc.Get("DecorNpc.State.Shown", state.Placed), null, ImGuiColors.DalamudGrey);
            case DecorNpcStatus.Partial:
                return (state.Placed < state.Expected
                        ? Loc.Get("DecorNpc.State.PartialCount", state.Placed, state.Expected)
                        : Loc.Get("DecorNpc.State.PartialLook", state.Placed),
                    state.MissingFiles > 0 ? Loc.Get("DecorNpc.State.MissingFiles", state.MissingFiles) : null,
                    ImGuiColors.DalamudYellow);
            case DecorNpcStatus.Hidden:
                return (Loc.Get("DecorNpc.State.Hidden"), null, ImGuiColors.DalamudGrey);
            case DecorNpcStatus.Disabled:
                return (Loc.Get("DecorNpc.State.Disabled"), Loc.Get("DecorNpc.State.Disabled.Tooltip"), ImGuiColors.DalamudGrey);
            case DecorNpcStatus.InDuty:
                return (Loc.Get("DecorNpc.State.InDuty"), null, ImGuiColors.DalamudGrey);
            case DecorNpcStatus.OutOfReach:
                return (Loc.Get("DecorNpc.State.OutOfReach"), null, ImGuiColors.DalamudGrey);
            case DecorNpcStatus.LimitReached:
                return (Loc.Get("DecorNpc.State.LimitReached"), Loc.Get("DecorNpc.State.LimitReached.Tooltip"), ImGuiColors.DalamudYellow);
            case DecorNpcStatus.TooLarge:
                return (Loc.Get("DecorNpc.State.TooLarge"),
                    Loc.Get("DecorNpc.State.TooLarge.Tooltip", StageNpcLimits.MaxModBytes >> 20), ImGuiColors.DalamudYellow);
            case DecorNpcStatus.Failed:
                return (Loc.Get("DecorNpc.State.Failed"), Loc.Get("DecorNpc.State.Failed.Tooltip"), ImGuiColors.DalamudYellow);
            default:
                return (string.Empty, null, ImGuiColors.DalamudGrey);
        }
    }

    private static (string Text, string? Tooltip, Vector4 Color) WithCrowdWarning((string Text, string? Tooltip, Vector4 Color) shown, int onScreen, bool canHide)
    {
        if (onScreen < StageNpcLimits.CrowdedCount) return shown;
        string? tooltip = shown.Tooltip;
        if (canHide) tooltip = (tooltip == null ? string.Empty : tooltip + "\n") + Loc.Get("DecorNpc.State.Crowded.Tooltip");
        return (shown.Text + " · " + Loc.Get("DecorNpc.State.Crowded"), tooltip, shown.Color);
    }

    private static string FormatNpcCount(int count)
        => count == 1 ? Loc.Get("DecorNpc.Count.One", count) : Loc.Get("DecorNpc.Count.Many", count);

    private int DrawDecorNpcCount(string? sourcePath, float width)
    {
        if (_decorNpcService == null || sourcePath == null) return 0;

        int count = _decorNpcService.CountForSource(sourcePath);
        if (count == 0) return 0;

        ImGuiHelpers.ScaledDummy(2f);
        UiSharedService.ColorTextWrapped(FormatNpcCount(count), ImGuiColors.DalamudGrey, ImGui.GetCursorPosX() + width);
        UiSharedService.AttachToolTip(Loc.Get("DecorNpc.Field.Tooltip"));
        using var pushId = ImRaii.PushId("decorNpcs");
        if (CapsuleButton.Draw(Loc.Get("Places.Ui.Decor.EditNpcs"), FontAwesomeIcon.Users))
            Mediator.Publish(new OpenDecorNpcEditorMessage(sourcePath, Path.GetFileNameWithoutExtension(sourcePath)));
        return count;
    }

    private static bool DrawNpcLossPrompt(string stageName, bool canConfirm, out bool cancelled)
    {
        using var pushId = ImRaii.PushId("npcLoss");
        ImGuiHelpers.ScaledDummy(4f);
        UiSharedService.ColorTextWrapped(Loc.Get("DecorNpc.Republish.Loss", stageName), ImGuiColors.DalamudYellow);
        cancelled = CapsuleButton.Draw(Loc.Get("Stages.Edit.Cancel"));
        ImGui.SameLine();
        using (ImRaii.Disabled(!canConfirm))
        {
            return CapsuleButton.Draw(Loc.Get("DecorNpc.Republish.WithoutNpcs"), role: CapsuleButtonRole.Warning) && canConfirm;
        }
    }

    private void DrawStageOptions(bool enabled)
    {
        UiSharedService.BeginSectionCard(Loc.Get("Stages.Options"), FontAwesomeIcon.SlidersH);
        using var disabled = ImRaii.Disabled(!enabled);

        bool showSeveral = _mareConfigService.Current.StageShowSeveral;
        if (ToggleSwitch.Draw(Loc.Get("Stages.Several", DecorLimitPolicy.MaxShown), ref showSeveral))
        {
            _mareConfigService.Current.StageShowSeveral = showSeveral;
            _mareConfigService.Save();
            if (_stageShareManager != null) _ = _stageShareManager.ApplyShownLimitAsync();
            _arrivalOffers?.Reconsider();
        }
        UiSharedService.ColorTextWrapped(Loc.Get("Stages.Several.Help"), ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(6f);

        bool clampShadowRanges = _mareConfigService.Current.StageClampShadowRanges;
        if (ToggleSwitch.Draw(Loc.Get("Stages.ShadowRange"), ref clampShadowRanges))
        {
            _mareConfigService.Current.StageClampShadowRanges = clampShadowRanges;
            _mareConfigService.Save();
        }
        UiSharedService.ColorTextWrapped(Loc.Get("Stages.ShadowRange.Help"), ImGuiColors.DalamudGrey);

        if (!_stageFolderOverrideLoaded)
        {
            _stageFolderOverrideLoaded = true;
            _stageFolderOverride = _mareConfigService.Current.StagehandStagesPathOverride ?? string.Empty;
        }

        ImGuiHelpers.ScaledDummy(6f);
        DrawDecorFieldLabel(Loc.Get("Stages.Folder"));
        ImGui.SetNextItemWidth(MathF.Min(StageFieldWidth * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));
        if (ImGui.InputTextWithHint("##stageFolder", Loc.Get("Stages.Folder.Hint"), ref _stageFolderOverride, 512, ImGuiInputTextFlags.EnterReturnsTrue))
        {
            _mareConfigService.Current.StagehandStagesPathOverride = string.IsNullOrWhiteSpace(_stageFolderOverride) ? null : _stageFolderOverride.Trim();
            _mareConfigService.Save();
        }
        UiSharedService.ColorTextWrapped(Loc.Get("Stages.Folder.Help"), ImGuiColors.DalamudGrey);
    }

    private static string StageLabel(LocalStageDefinition stage)
        => string.IsNullOrWhiteSpace(stage.Name) ? stage.Filename : stage.Name;
}
