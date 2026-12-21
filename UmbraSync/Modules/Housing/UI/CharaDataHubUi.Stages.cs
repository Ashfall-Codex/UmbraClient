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
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private const float StageFieldWidth = 480f;
    private const float StagePagePadding = 8f;

    private static readonly TimeSpan StageLocationPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan LocalStagesPollInterval = TimeSpan.FromSeconds(3);

    private PolledUiValue<StageLocationDto?>? _stageLocationPoll;
    private PolledUiValue<LocalStageDefinition[]>? _localStagesPoll;
    private bool _stagesInitialized;
    private bool _stagePublishOpen;
    private DateTime _stagehandLinkCopiedAt = DateTime.MinValue;
    private string _stageSelectedFilename = string.Empty;
    private string _stageDescription = string.Empty;
    private bool _stageToAll = true;
    private readonly List<string> _stageAllowedIndividuals = new();
    private readonly List<string> _stageAllowedSyncshells = new();
    private Guid? _stageEditingId;
    private string _stageEditDescription = string.Empty;
    private bool _stageEditToAll;
    private readonly List<string> _stageEditAllowedIndividuals = new();
    private readonly List<string> _stageEditAllowedSyncshells = new();
    private string _stageFolderOverride = string.Empty;
    private bool _stageFolderOverrideLoaded;

    private void DrawStagesPage()
    {
        var manager = _stageShareManager;
        if (manager == null) return;

        if (!_uiSharedService.ApiController.IsConnected)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Unlink,
                Loc.Get("EmptyState.ServerRequired.Title"), Loc.Get("EmptyState.ServerRequired.Hint"));
            return;
        }

        if (!manager.IsStagehandAvailable)
        {
            UiSharedService.BeginSectionCard(Loc.Get("Stages.Title"), FontAwesomeIcon.Cubes);
            UiSharedService.ColorTextWrapped(Loc.Get("Stages.StagehandMissing"), ImGuiColors.DalamudYellow);
            string reason = manager.StagehandUnavailableReason;
            if (!string.IsNullOrEmpty(reason))
                UiSharedService.TextWrapped(reason);
            ImGuiHelpers.ScaledDummy(3);
            UiSharedService.ColorTextWrapped(Loc.Get("Stages.StagehandRepo.Hint"), ImGuiColors.DalamudGrey);
            ImGuiHelpers.ScaledDummy(2);
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Copy, Loc.Get("Stages.StagehandRepo")))
            {
                ImGui.SetClipboardText(Constants.StagehandRepoUrl);
                _stagehandLinkCopiedAt = DateTime.UtcNow;
            }
            bool linkJustCopied = (DateTime.UtcNow - _stagehandLinkCopiedAt).TotalSeconds < 2;
            UiSharedService.AttachToolTip(linkJustCopied ? Loc.Get("Stages.StagehandRepo.Copied") : Constants.StagehandRepoUrl);
            UiSharedService.EndSectionCard();
            return;
        }

        if (!_stagesInitialized && !manager.IsBusy)
        {
            _stagesInitialized = true;
            _ = manager.RefreshAsync();
            _ = manager.RefreshAvailableHereAsync();
        }

        _stageLocationPoll ??= new PolledUiValue<StageLocationDto?>(manager.GetLocationAsync, StageLocationPollInterval, null);
        _localStagesPoll ??= new PolledUiValue<LocalStageDefinition[]>(manager.GetLocalStagesAsync, LocalStagesPollInterval, []);
        StageLocationDto? location = _stageLocationPoll.Poll(_logger);
        LocalStageDefinition[] localStages = _localStagesPoll.Poll(_logger);

        if (DrawStagePageHeader(Loc.Get("Stages.Intro"), Loc.Get("Stages.Publish.Open"), FontAwesomeIcon.Upload))
            _stagePublishOpen = !_stagePublishOpen;
        DrawStagePageStatus(manager.IsBusy ? manager.ProgressStatus ?? Loc.Get("Stages.Processing") : null,
            manager.LastError, manager.LastSuccess);

        if (_stagePublishOpen)
            DrawStagePublishForm(manager, location, localStages);
        DrawStagesAppliedHere(manager, location);
        DrawStageOwnShares(manager, localStages);
        DrawStageOptions();
        UiSharedService.EndSectionCard();
    }

    private static Vector2 BeginTrailingRow(float rowWidth, float trailingWidth, out float textLimitX)
    {
        float startX = ImGui.GetCursorPosX();
        float rowY = ImGui.GetCursorPosY();
        textLimitX = startX + rowWidth - trailingWidth - ImGui.GetStyle().ItemSpacing.X * 2f;
        ImGui.SetCursorPosY(rowY + MathF.Max(0f, (CapsuleButton.HitRegionHeight - ImGui.GetTextLineHeight()) / 2f));
        return new Vector2(startX + rowWidth - trailingWidth, rowY);
    }

    private static bool DrawStagePageHeader(string intro, string actionLabel, FontAwesomeIcon actionIcon)
    {
        float pad = StagePagePadding * ImGuiHelpers.GlobalScale;
        using var indent = ImRaii.PushIndent(pad, false);
        var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X - pad, CapsuleButton.MeasureWidth(actionLabel, actionIcon), out float limit);
        ImGui.PushTextWrapPos(limit);
        ImGui.TextColored(ImGuiColors.DalamudGrey, intro);
        ImGui.PopTextWrapPos();
        ImGui.SameLine();
        ImGui.SetCursorPos(pos);
        return CapsuleButton.Draw(actionLabel, actionIcon);
    }

    private static void DrawStagePageStatus(string? progress, string? error, string? success, string? warning = null)
    {
        bool hasProgress = !string.IsNullOrEmpty(progress);
        bool hasError = !string.IsNullOrEmpty(error);
        bool hasSuccess = !hasError && !string.IsNullOrEmpty(success);
        bool hasWarning = !string.IsNullOrEmpty(warning);
        if (hasProgress || hasError || hasSuccess || hasWarning)
        {
            float pad = StagePagePadding * ImGuiHelpers.GlobalScale;
            using var indent = ImRaii.PushIndent(pad, false);
            float wrap = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - pad;
            if (hasWarning) UiSharedService.ColorTextWrapped(warning!, ImGuiColors.DalamudYellow, wrap);
            if (hasProgress) UiSharedService.ColorTextWrapped(progress!, ImGuiColors.DalamudYellow, wrap);
            if (hasError) UiSharedService.ColorTextWrapped(error!, ImGuiColors.DalamudRed, wrap);
            if (hasSuccess) UiSharedService.ColorTextWrapped(success!, ImGuiColors.HealerGreen, wrap);
        }
        ImGuiHelpers.ScaledDummy(2f);
    }

    private static bool DrawStageFormFooter(string? hint, string cancelLabel, string confirmLabel, FontAwesomeIcon confirmIcon,
        bool canConfirm, string? confirmTooltip, out bool cancelled)
    {
        float trailing = CapsuleButton.MeasureWidth(cancelLabel) + ImGui.GetStyle().ItemSpacing.X + CapsuleButton.MeasureWidth(confirmLabel, confirmIcon);
        var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, trailing, out float limit);
        if (!string.IsNullOrEmpty(hint))
        {
            ImGui.PushTextWrapPos(limit);
            ImGui.TextColored(ImGuiColors.DalamudGrey, hint);
            ImGui.PopTextWrapPos();
            ImGui.SameLine();
        }
        ImGui.SetCursorPos(pos);
        cancelled = CapsuleButton.Draw(cancelLabel);
        ImGui.SameLine();
        ImGui.SetCursorPosY(pos.Y);
        bool confirmed;
        using (ImRaii.Disabled(!canConfirm))
        {
            confirmed = CapsuleButton.Draw(confirmLabel, confirmIcon) && canConfirm;
        }
        if (!string.IsNullOrEmpty(confirmTooltip))
            UiSharedService.AttachToolTip(confirmTooltip);
        return confirmed;
    }

    private static void DrawStageRow(StageShareManager stages, Guid id, string name, bool visible, bool applied, string origin, string? description)
    {
        using var pushId = ImRaii.PushId(id.ToString("N"));
        float scale = ImGuiHelpers.GlobalScale;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        string label = visible ? Loc.Get("DecorCatalog.Hide") : Loc.Get("DecorCatalog.DisplayHere");
        string shownOrigin = visible ? Loc.Get("Stages.Row.Displayed") + " · " + origin : origin;
        string fullName = string.IsNullOrEmpty(name) ? id.ToString("D", CultureInfo.InvariantCulture) : name;

        var pos = BeginTrailingRow(ImGui.GetContentRegionAvail().X, CapsuleButton.MeasureWidth(label), out float limit);
        float nameWidth = MathF.Max(80f * scale, limit - ImGui.GetCursorPosX() - ImGui.CalcTextSize(shownOrigin).X - spacing);
        string shownName = UiSharedService.TruncateToWidth(fullName, nameWidth);
        if (visible)
            UiSharedService.ColorText(shownName, UiSharedService.AccentColor);
        else
            ImGui.TextUnformatted(shownName);
        if (!string.IsNullOrEmpty(description))
            UiSharedService.AttachToolTip(description);
        else if (shownName.Length != fullName.Length)
            UiSharedService.AttachToolTip(fullName);

        ImGui.SameLine();
        UiSharedService.ColorText(UiSharedService.TruncateToWidth(shownOrigin, MathF.Max(40f * scale, limit - ImGui.GetCursorPosX())), ImGuiColors.DalamudGrey);

        ImGui.SameLine();
        ImGui.SetCursorPos(pos);
        using (ImRaii.Disabled(stages.IsBusy))
        {
            if (CapsuleButton.Draw(label))
            {
                if (visible) _ = stages.HideStageAsync(id);
                else if (applied) _ = stages.ShowAppliedAsync(id);
                else _ = stages.ShowStageAsync(id);
            }
        }
        UiSharedService.AttachToolTip(visible ? Loc.Get("Stages.Hide") : Loc.Get("Stages.Show"));
    }

    private void DrawAppliedStageRows(StageShareManager stages, bool catalogOnly)
    {
        foreach (var stage in stages.AppliedStages)
        {
            bool fromCatalog = stage.Source == StageShareManager.AppliedStageSource.Catalog;
            if (catalogOnly && !fromCatalog) continue;
            string source = fromCatalog ? Loc.Get("DecorCatalog.AppliedOrigin") : Loc.Get("Stages.Origin.Share");
            DrawStageRow(stages, stage.ShareId, stage.StageName, stage.Visible, true, source + " · " + FormatPairLabel(stage.OwnerUid), null);
        }
    }

    private void DrawStagePublishForm(StageShareManager manager, StageLocationDto? location, LocalStageDefinition[] localStages)
    {
        UiSharedService.BeginSectionCard(Loc.Get("Stages.Publish.Title"), FontAwesomeIcon.Upload);
        using var pushId = ImRaii.PushId("stagePublish");
        float scale = ImGuiHelpers.GlobalScale;

        ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("Stages.CurrentLocation"));
        ImGui.SameLine();
        if (location == null)
        {
            ImGui.TextUnformatted(Loc.Get("Stages.LocationUnknown"));
        }
        else
        {
            ImGui.TextUnformatted(UiSharedService.TruncateToWidth(FormatStageLocationReadable(location.Value), ImGui.GetContentRegionAvail().X));
            UiSharedService.AttachToolTip(FormatStageLocation(location.Value));
        }
        ImGuiHelpers.ScaledDummy(4f);

        if (localStages.Length == 0)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Stages.NoLocalStage"), ImGuiColors.DalamudGrey);
            UiSharedService.ColorTextWrapped(Loc.Get("Stages.Folder.Pointer"), ImGuiColors.DalamudGrey);
            return;
        }

        float fieldWidth = MathF.Min(StageFieldWidth * scale, ImGui.GetContentRegionAvail().X);
        int selectedIndex = Array.FindIndex(localStages, s => string.Equals(s.Filename, _stageSelectedFilename, StringComparison.Ordinal));
        string preview = selectedIndex >= 0 ? StageLabel(localStages[selectedIndex]) : Loc.Get("Stages.SelectStage");
        DrawDecorFieldLabel(Loc.Get("Stages.LocalStage"));
        ImGui.SetNextItemWidth(fieldWidth);
        using (var combo = UiSharedService.Combo("##stageSelect", preview))
        {
            if (combo)
            {
                for (int i = 0; i < localStages.Length; i++)
                {
                    using var id = ImRaii.PushId(i);
                    if (ImGui.Selectable(StageLabel(localStages[i]), i == selectedIndex))
                        _stageSelectedFilename = localStages[i].Filename;
                }
            }
        }

        bool selectedMissing = false;
        if (selectedIndex >= 0)
        {
            string? path = manager.ResolveLocalStagePath(localStages[selectedIndex]);
            selectedMissing = path == null || !File.Exists(path);
            if (selectedMissing)
            {
                UiSharedService.ColorTextWrapped(Loc.Get("Stages.Error.FileNotFound"), ImGuiColors.DalamudRed);
                UiSharedService.ColorTextWrapped(Loc.Get("Stages.Folder.Pointer"), ImGuiColors.DalamudGrey);
            }
        }

        ImGuiHelpers.ScaledDummy(4f);
        DrawDecorFieldLabel(Loc.Get("Stages.Description"));
        ImGui.SetNextItemWidth(fieldWidth);
        ImGui.InputTextWithHint("##stageDescription", Loc.Get("Stages.Description.Hint"), ref _stageDescription, StageShareManager.MaxDescriptionLength);

        ImGuiHelpers.ScaledDummy(4f);
        DrawStageAccessEditor("stagePublishAccess", ref _stageToAll, _stageAllowedIndividuals, _stageAllowedSyncshells);

        ImGuiHelpers.ScaledDummy(6f);
        string? blocked = null;
        if (selectedIndex < 0) blocked = Loc.Get("DecorCatalog.Publish.Blocked.SelectStage");
        else if (selectedMissing) blocked = Loc.Get("DecorCatalog.Publish.Blocked.FileMissing");
        else if (location == null) blocked = Loc.Get("Stages.Publish.Blocked.Location");
        bool canPublish = blocked == null && !manager.IsBusy;

        if (DrawStageFormFooter(blocked, Loc.Get("Stages.Edit.Cancel"), Loc.Get("Stages.Publish"), FontAwesomeIcon.Upload,
                canPublish, Loc.Get("Stages.Publish.Tooltip"), out bool cancelled))
        {
            var (individuals, syncshells) = ResolveStageAccess(_stageToAll, _stageAllowedIndividuals, _stageAllowedSyncshells);
            _ = manager.PublishAsync(localStages[selectedIndex], location!.Value, _stageDescription, individuals, syncshells);
            _stageDescription = string.Empty;
            _stageToAll = true;
            _stageAllowedIndividuals.Clear();
            _stageAllowedSyncshells.Clear();
            _stagePublishOpen = false;
        }
        if (cancelled)
            _stagePublishOpen = false;
    }

    private void DrawStagesAppliedHere(StageShareManager manager, StageLocationDto? location)
    {
        string? place = null;
        string? placeTooltip = null;
        if (location != null)
        {
            place = UiSharedService.TruncateToWidth(FormatStageLocationReadable(location.Value), ImGui.GetContentRegionAvail().X * 0.6f);
            placeTooltip = FormatStageLocation(location.Value);
        }
        UiSharedService.BeginSectionCard(Loc.Get("Stages.AppliedHere"), FontAwesomeIcon.Eye, place, placeTooltip);

        var available = manager.AvailableStages;
        var applied = manager.AppliedStages;
        bool catalogApplied = false;
        foreach (var stage in applied)
        {
            if (stage.Source != StageShareManager.AppliedStageSource.Catalog) continue;
            catalogApplied = true;
            break;
        }

        bool empty = available.Count == 0 && !catalogApplied;
        if (empty)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Stages.NoneApplied"), ImGuiColors.DalamudGrey);
        }
        else
        {
            if (location != null)
            {
                UiSharedService.ColorTextWrapped(StageShareManager.IsIndoor(location.Value)
                    ? Loc.Get("Stages.Here.Help.Indoor")
                    : Loc.Get("Stages.Here.Help.Outdoor"), ImGuiColors.DalamudGrey);
            }
            foreach (var entry in available)
            {
                StageShareManager.AppliedStage? match = null;
                foreach (var stage in applied)
                {
                    if (stage.ShareId != entry.Id) continue;
                    match = stage;
                    break;
                }
                DrawStageRow(manager, entry.Id, entry.StageName, match?.Visible == true, match != null,
                    Loc.Get("Stages.Origin.Share") + " · " + FormatPairLabel(entry.OwnerUid), entry.Description);
            }
            DrawAppliedStageRows(manager, catalogOnly: true);
        }

        float rowY = ImGui.GetCursorPosY();
        using (ImRaii.Disabled(manager.IsBusy))
        {
            if (CapsuleButton.Draw(Loc.Get("Stages.RefreshHere"), FontAwesomeIcon.Sync))
            {
                _ = manager.RefreshAsync();
                _ = manager.RefreshAvailableHereAsync();
            }
        }
        UiSharedService.AttachToolTip(Loc.Get("Stages.RefreshHere.Tooltip"));

        if (applied.Count > 0)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosY(rowY);
            using (ImRaii.Disabled(manager.IsBusy))
            {
                if (CapsuleButton.Draw(Loc.Get("Stages.HideAll")))
                    _ = manager.RemoveAllAppliedAsync("demande manuelle");
            }
            UiSharedService.AttachToolTip(Loc.Get("Stages.HideAll.Tooltip"));
        }
        else if (empty && _decorCatalogManager != null)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosY(rowY);
            if (CapsuleButton.Draw(Loc.Get("Stages.BrowseCatalog"), FontAwesomeIcon.Store))
                _hubPage = HubPage.DecorCatalog;
        }
    }

    private void DrawStageOwnShares(StageShareManager manager, LocalStageDefinition[] localStages)
    {
        UiSharedService.BeginSectionCard(Loc.Get("Stages.OwnShares"), FontAwesomeIcon.List);

        if (manager.OwnShares.Count == 0)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("Stages.NoOwnShares"), ImGuiColors.DalamudGrey);
            return;
        }

        using (var table = ImRaii.Table("stage-own-shares", 5, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter))
        {
            if (!table) return;
            ImGui.TableSetupColumn(Loc.Get("Stages.Column.Name"));
            ImGui.TableSetupColumn(Loc.Get("Stages.Column.Location"));
            ImGui.TableSetupColumn(Loc.Get("Stages.Column.Created"));
            ImGui.TableSetupColumn(Loc.Get("Stages.Column.Access"));
            ImGui.TableSetupColumn(Loc.Get("Stages.Column.Actions"), ImGuiTableColumnFlags.WidthFixed, 200f * ImGuiHelpers.GlobalScale);
            ImGui.TableHeadersRow();

            foreach (var entry in manager.OwnShares.ToArray())
            {
                using var rowId = ImRaii.PushId(entry.Id.ToString("N"));
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(string.IsNullOrEmpty(entry.StageName) ? entry.Id.ToString("D", CultureInfo.InvariantCulture) : entry.StageName);
                if (!string.IsNullOrEmpty(entry.Description))
                    UiSharedService.AttachToolTip(entry.Description);

                ImGui.TableNextColumn();
                string place = FormatStageLocationReadable(entry.Location);
                ImGui.TextUnformatted(UiSharedService.TruncateToWidth(place, ImGui.GetContentRegionAvail().X));
                UiSharedService.AttachToolTip(place + "\n" + FormatStageLocation(entry.Location));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Loc.Get("Stages.Access.Summary", entry.AllowedIndividuals.Count, entry.AllowedSyncshells.Count));
                if (ImGui.IsItemHovered())
                    DrawStageAccessTooltip(entry);

                ImGui.TableNextColumn();
                if (ImGui.SmallButton(Loc.Get("HousingScenario.Edit")))
                {
                    if (_stageEditingId == entry.Id)
                    {
                        _stageEditingId = null;
                    }
                    else
                    {
                        _stageEditingId = entry.Id;
                        _stageEditDescription = entry.Description;
                        _stageEditAllowedIndividuals.Clear();
                        _stageEditAllowedIndividuals.AddRange(entry.AllowedIndividuals);
                        _stageEditAllowedSyncshells.Clear();
                        _stageEditAllowedSyncshells.AddRange(entry.AllowedSyncshells);
                        _stageEditToAll = IsStageAccessForAll(entry);
                    }
                }

                string? sourcePath = manager.GetSourceFile(entry.Id);
                LocalStageDefinition? source = null;
                if (sourcePath != null)
                {
                    foreach (var local in localStages)
                    {
                        if (string.Equals(manager.ResolveLocalStagePath(local), sourcePath, StringComparison.OrdinalIgnoreCase))
                        {
                            source = local;
                            break;
                        }
                    }
                }
                if (source != null)
                {
                    ImGui.SameLine();
                    bool pending = manager.PendingRepublish.ContainsKey(entry.Id);
                    using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow, pending))
                    using (ImRaii.Disabled(manager.IsBusy))
                    {
                        if (ImGui.SmallButton(Loc.Get("Stages.Republish")))
                        {
                            _ = manager.PublishAsync(source.Value, entry.Location, entry.Description,
                                [.. entry.AllowedIndividuals], [.. entry.AllowedSyncshells], entry.Id);
                        }
                    }
                    UiSharedService.AttachToolTip(pending ? Loc.Get("Stages.EditedLocally") : Loc.Get("Stages.Republish.Tooltip"));
                }

                ImGui.SameLine();
                using (ImRaii.Disabled(!UiSharedService.CtrlPressed() || manager.IsBusy))
                {
                    if (ImGui.SmallButton(Loc.Get("HousingShare.Delete")))
                    {
                        _ = manager.DeleteAsync(entry.Id);
                        if (_stageEditingId == entry.Id) _stageEditingId = null;
                    }
                }
                UiSharedService.AttachToolTip(Loc.Get("Stages.Delete.Tooltip"));
            }
        }

        if (_stageEditingId == null) return;
        var editEntry = manager.OwnShares.FirstOrDefault(s => s.Id == _stageEditingId);
        if (editEntry == null)
        {
            _stageEditingId = null;
            return;
        }

        using var editId = ImRaii.PushId("stageEdit");
        ImGuiHelpers.ScaledDummy(5);
        UiSharedService.DistanceSeparator();
        ImGui.TextUnformatted(Loc.Get("Stages.Edit.Title", editEntry.StageName));
        ImGuiHelpers.ScaledDummy(2f);
        DrawDecorFieldLabel(Loc.Get("Stages.Description"));
        ImGui.SetNextItemWidth(MathF.Min(StageFieldWidth * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));
        ImGui.InputTextWithHint("##stageEditDescription", Loc.Get("Stages.Description.Hint"), ref _stageEditDescription, StageShareManager.MaxDescriptionLength);
        ImGuiHelpers.ScaledDummy(4f);
        DrawStageAccessEditor("stageEditAccess", ref _stageEditToAll, _stageEditAllowedIndividuals, _stageEditAllowedSyncshells);
        ImGuiHelpers.ScaledDummy(6f);
        if (DrawStageFormFooter(null, Loc.Get("Stages.Edit.Cancel"), Loc.Get("Stages.Edit.Save"), FontAwesomeIcon.Save,
                !manager.IsBusy, null, out bool cancelled))
        {
            var (individuals, syncshells) = ResolveStageAccess(_stageEditToAll, _stageEditAllowedIndividuals, _stageEditAllowedSyncshells);
            _ = manager.UpdateVisibilityAsync(editEntry.Id, _stageEditDescription, individuals, syncshells);
            _stageEditingId = null;
        }
        if (cancelled)
            _stageEditingId = null;
    }

    private void DrawStageOptions()
    {
        UiSharedService.BeginSectionCard(Loc.Get("Stages.Options"), FontAwesomeIcon.SlidersH);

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

    private void DrawStageAccessEditor(string id, ref bool toAll, List<string> individuals, List<string> syncshells)
    {
        using var pushId = ImRaii.PushId(id);
        DrawDecorFieldLabel(Loc.Get("Stages.Access.Label"));
        if (ImGui.RadioButton(Loc.Get("Stages.Access.All"), toAll)) toAll = true;
        if (ImGui.RadioButton(Loc.Get("Stages.Access.Restricted"), !toAll)) toAll = false;
        if (toAll) return;

        using (ImRaii.PushIndent())
        {
            ImGuiHelpers.ScaledDummy(2f);
            DrawDecorFieldLabel(Loc.Get("Stages.Access.Pairs"));
            DrawPairPicker("stagePair" + id, string.Empty, individuals, uid =>
            {
                if (!individuals.Contains(uid, StringComparer.OrdinalIgnoreCase)) individuals.Add(uid);
            });
            foreach (var uid in individuals.ToArray())
            {
                using var uidId = ImRaii.PushId("uid" + uid);
                ImGui.BulletText(FormatPairLabel(uid));
                ImGui.SameLine();
                if (ImGui.SmallButton(Loc.Get("HousingScenario.Remove")))
                    individuals.Remove(uid);
            }

            ImGuiHelpers.ScaledDummy(2f);
            DrawDecorFieldLabel(Loc.Get("Stages.Access.Syncshells"));
            DrawStageSyncshellPicker("stageShell" + id, syncshells);
            foreach (var gid in syncshells.ToArray())
            {
                using var gidId = ImRaii.PushId("gid" + gid);
                ImGui.BulletText(FormatSyncshellLabel(gid));
                ImGui.SameLine();
                if (ImGui.SmallButton(Loc.Get("HousingScenario.Remove")))
                    syncshells.Remove(gid);
            }
        }
    }

    private void DrawStageSyncshellPicker(string id, List<string> chosen)
    {
        ImGui.SetNextItemWidth(220f * ImGuiHelpers.GlobalScale);
        using var combo = UiSharedService.Combo("##" + id, Loc.Get("Stages.Access.PickSyncshell"));
        if (!combo) return;

        foreach (var group in _pairManager.Groups.Values
            .OrderBy(g => _serverConfigurationManager.GetNoteForGid(g.GID) ?? g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase))
        {
            string gid = group.GID;
            bool already = chosen.Contains(gid, StringComparer.OrdinalIgnoreCase);
            using (ImRaii.Disabled(already))
            {
                if (ImGui.Selectable(FormatSyncshellLabel(gid) + "##" + gid, false))
                    chosen.Add(gid);
            }
        }
    }

    private void DrawStageAccessTooltip(StageShareEntryDto entry)
    {
        ImGui.BeginTooltip();
        if (entry.AllowedIndividuals.Count > 0)
        {
            ImGui.TextUnformatted(Loc.Get("Stages.Access.Pairs"));
            foreach (var uid in entry.AllowedIndividuals)
                ImGui.BulletText(FormatPairLabel(uid));
        }
        if (entry.AllowedSyncshells.Count > 0)
        {
            ImGui.TextUnformatted(Loc.Get("Stages.Access.Syncshells"));
            foreach (var gid in entry.AllowedSyncshells)
                ImGui.BulletText(FormatSyncshellLabel(gid));
        }
        if (entry.AllowedIndividuals.Count == 0 && entry.AllowedSyncshells.Count == 0)
            ImGui.TextDisabled(Loc.Get("Stages.Access.Public"));
        ImGui.EndTooltip();
    }

    private (List<string> Individuals, List<string> Syncshells) ResolveStageAccess(bool toAll, List<string> individuals, List<string> syncshells)
    {
        if (!toAll) return ([.. individuals], [.. syncshells]);
        return (_pairManager.DirectPairs.Select(p => p.UserData.UID).ToList(), _pairManager.Groups.Values.Select(g => g.GID).ToList());
    }

    private bool IsStageAccessForAll(StageShareEntryDto entry)
    {
        var allUids = new HashSet<string>(_pairManager.DirectPairs.Select(p => p.UserData.UID), StringComparer.OrdinalIgnoreCase);
        var allGids = new HashSet<string>(_pairManager.Groups.Values.Select(g => g.GID), StringComparer.OrdinalIgnoreCase);
        return allUids.SetEquals(entry.AllowedIndividuals) && allGids.SetEquals(entry.AllowedSyncshells);
    }

    private static string StageLabel(LocalStageDefinition stage)
        => string.IsNullOrWhiteSpace(stage.Name) ? stage.Filename : stage.Name;

    private string FormatStageLocationReadable(StageLocationDto location)
    {
        string text = _dalamudUtilService.TerritoryData.Value.TryGetValue(location.TerritoryId, out string? territory) && !string.IsNullOrWhiteSpace(territory)
            ? territory
            : location.TerritoryId.ToString(CultureInfo.InvariantCulture);
        if (location.WorldId <= ushort.MaxValue && _dalamudUtilService.WorldData.Value.TryGetValue((ushort)location.WorldId, out string? world))
            text += " · " + world;
        if (location.WardId >= 0) text += " · " + Loc.Get("Stages.Location.Ward", location.WardId);
        if (location.HouseId >= 0) text += " · " + Loc.Get("Stages.Location.Plot", location.HouseId);
        if (location.RoomId >= 0) text += " · " + Loc.Get("Stages.Location.Room", location.RoomId);
        return text;
    }

    private static string FormatStageLocation(StageLocationDto location)
        => Loc.Get("Stages.LocationFormat",
            location.WorldId, location.TerritoryId, StagePart(location.WardId), StagePart(location.HouseId), StagePart(location.RoomId));

    private static string StagePart(int value)
        => value < 0 ? "–" : value.ToString(CultureInfo.InvariantCulture);
}
