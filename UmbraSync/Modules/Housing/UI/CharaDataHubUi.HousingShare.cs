using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Globalization;
using System.Numerics;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.API.Dto.HousingScenario;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Modules.Housing.UI;
using UmbraSync.Services.Mediator;
using UmbraSync.UI.Components;

namespace UmbraSync.UI;

public sealed partial class CharaDataHubUi
{
    private readonly PolledUiValue<LocationInfo> _housingLocationPoll;
    private bool _housingScenarioInitialized;
    private List<HousingNpcScenario> _localScenes = new();
    private string _housingScenarioSelectedId = string.Empty;
    private string _housingScenarioDescription = string.Empty;
    private bool _housingScenarioToAll = true;
    private readonly List<string> _housingScenarioAllowedIndividuals = new();
    private readonly List<string> _housingScenarioAllowedSyncshells = new();
    private string _housingScenarioIndividualDropdownSelection = string.Empty;
    private string _housingScenarioIndividualInput = string.Empty;
    private string _housingScenarioSyncshellDropdownSelection = string.Empty;
    private string _housingScenarioSyncshellInput = string.Empty;
    private Guid? _housingScenarioEditingId;
    private string _housingScenarioEditDescription = string.Empty;
    private bool _housingScenarioEditToAll;
    private readonly List<string> _housingScenarioEditAllowedIndividuals = new();
    private readonly List<string> _housingScenarioEditAllowedEditors = new();
    private string _housingScenarioEditEditorInput = string.Empty;
    private readonly Dictionary<string, string> _pairPickerSearch = new(StringComparer.Ordinal);
    private readonly List<string> _housingScenarioEditAllowedSyncshells = new();
    private string _housingScenarioEditIndividualDropdownSelection = string.Empty;
    private string _housingScenarioEditIndividualInput = string.Empty;
    private string _housingScenarioEditSyncshellDropdownSelection = string.Empty;
    private string _housingScenarioEditSyncshellInput = string.Empty;

    private string _housingShareDescription = string.Empty;
    private bool _housingShareInitialized;
    private bool _housingShareToAll = true;
    private readonly List<string> _housingShareAllowedIndividuals = new();
    private readonly List<string> _housingShareAllowedSyncshells = new();
    private string _housingShareIndividualDropdownSelection = string.Empty;
    private string _housingShareIndividualInput = string.Empty;
    private string _housingShareSyncshellDropdownSelection = string.Empty;
    private string _housingShareSyncshellInput = string.Empty;
    private bool _housingShareDisableSourceMods;
    private Guid? _housingShareEditingId;
    private string _housingShareEditDescription = string.Empty;
    private bool _housingShareEditToAll;
    private readonly List<string> _housingShareEditAllowedIndividuals = new();
    private readonly List<string> _housingShareEditAllowedSyncshells = new();
    private string _housingShareEditIndividualDropdownSelection = string.Empty;
    private string _housingShareEditIndividualInput = string.Empty;
    private string _housingShareEditSyncshellDropdownSelection = string.Empty;
    private string _housingShareEditSyncshellInput = string.Empty;

    private void DrawHousingShare(HubPage page)
    {
        if (!_uiSharedService.ApiController.IsConnected)
        {
            _uiSharedService.DrawEmptyState(FontAwesomeIcon.Unlink,
                Loc.Get("EmptyState.ServerRequired.Title"), Loc.Get("EmptyState.ServerRequired.Hint"));
            return;
        }

        if (page == HubPage.HousingFurniture)
        {
            using var id = ImRaii.PushId("housingFurniture");
            DrawHousingFurnitureSection();
        }
        else
        {
            using var id = ImRaii.PushId("housingScenario");
            DrawHousingScenarioSection();
        }
    }

    private void DrawHousingFurnitureSection()
    {
        var housingShareManager = _housingShareManager_housing;
        var scanner = _housingScanner;
        if (housingShareManager == null || scanner == null) return;

        if (!_housingShareInitialized && !housingShareManager.IsBusy)
        {
            _housingShareInitialized = true;
            _ = housingShareManager.RefreshAsync();
        }

        UiSharedService.BeginSectionCard(Loc.Get("HousingShare.Title"), FontAwesomeIcon.Couch);

        if (housingShareManager.IsBusy)
        {
            var progressText = housingShareManager.ProgressStatus ?? Loc.Get("HousingShare.Processing");
            UiSharedService.ColorTextWrapped(progressText, ImGuiColors.DalamudYellow);
        }
        if (!string.IsNullOrEmpty(housingShareManager.LastError))
        {
            UiSharedService.ColorTextWrapped(housingShareManager.LastError!, ImGuiColors.DalamudRed);
        }
        else if (!string.IsNullOrEmpty(housingShareManager.LastSuccess))
        {
            UiSharedService.ColorTextWrapped(housingShareManager.LastSuccess!, ImGuiColors.HealerGreen);
        }

        ImGuiHelpers.ScaledDummy(5);

        var currentLocation = _housingLocationPoll.Poll(_logger);
        bool isInsideHouse = currentLocation.HouseId != 0;
        bool isInHousingEditMode = _dalamudUtilService.IsInHousingMode;

        if (!isInsideHouse)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("HousingShare.NotInHousing"), ImGuiColors.DalamudGrey3);
        }
        else
        {
            ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingShare.ServerInfo"),
                currentLocation.ServerId, currentLocation.TerritoryId, currentLocation.WardId, currentLocation.HouseId));
            ImGuiHelpers.ScaledDummy(3);

            if (!isInHousingEditMode)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1.0f, 0.5f, 0.2f, 1.0f));
                ImGui.TextWrapped(Loc.Get("HousingShare.MustBeInHousingEditMode"));
                ImGui.PopStyleColor();
                ImGuiHelpers.ScaledDummy(3);
            }
            
            ImGuiHelpers.ScaledDummy(3);
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1.0f, 0.75f, 0.3f, 1.0f));
            _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle);
            ImGui.SameLine();
            ImGui.TextWrapped(Loc.Get("HousingShare.Warning.DefaultCollection"));
            ImGui.PopStyleColor();
            UiSharedService.BeginSectionCard(Loc.Get("HousingShare.Scanner"), FontAwesomeIcon.Search);

            if (scanner.IsScanning)
            {
                UiSharedService.ColorTextWrapped(
                    string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingShare.ScanResult"), scanner.CollectedFurnitureCount),
                    UiSharedService.AccentColor);
                ImGuiHelpers.ScaledDummy(3);

                if (CapsuleButton.Draw(Loc.Get("HousingShare.StopScan"), FontAwesomeIcon.Stop))
                {
                    scanner.StopScan();
                }
            }
            else
            {
                using (ImRaii.Disabled(!isInHousingEditMode))
                {
                    if (CapsuleButton.Draw(Loc.Get("HousingShare.ScanButton"), FontAwesomeIcon.Search))
                    {
                        scanner.StartScan(currentLocation);
                    }
                }
            }

            // Publish section
            if (scanner.CollectedFurnitureCount > 0)
            {
                UiSharedService.BeginSectionCard(Loc.Get("HousingShare.PublishButton"), FontAwesomeIcon.Upload);

                UiSharedService.ColorTextWrapped(
                    string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingShare.ScanResult"), scanner.CollectedFurnitureCount),
                    ImGuiColors.HealerGreen);

                ImGui.SetNextItemWidth(300);
                ImGui.InputTextWithHint("##housingShareDesc", Loc.Get("HousingShare.Description"), ref _housingShareDescription, 128);

                ImGuiHelpers.ScaledDummy(3);

                // Visibilité : checkbox tout partager
                ToggleSwitch.Draw("Partager à tous mes paires et syncshells", ref _housingShareToAll);

                if (!_housingShareToAll)
                {
                    // Visibility: Allowed individuals
                    DrawHousingShareIndividualDropdown();
                    ImGui.SameLine();
                    ImGui.SetNextItemWidth(220f);
                    if (ImGui.InputTextWithHint("##housingShareUidInput", "UID ou vanity", ref _housingShareIndividualInput, 32))
                    {
                        _housingShareIndividualDropdownSelection = string.Empty;
                    }
                    ImGui.SameLine();
                    var normalizedUid = NormalizeUidCandidate(_housingShareIndividualInput);
                    using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedUid)
                        || _housingShareAllowedIndividuals.Any(p => string.Equals(p, normalizedUid, StringComparison.OrdinalIgnoreCase))))
                    {
                        if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##housingUid"))
                        {
                            _housingShareAllowedIndividuals.Add(normalizedUid);
                            _housingShareIndividualInput = string.Empty;
                            _housingShareIndividualDropdownSelection = string.Empty;
                        }
                    }
                    ImGui.SameLine();
                    ImGui.TextUnformatted("UID synchronis\u00e9 \u00e0 ajouter");
                    _uiSharedService.DrawHelpText("Choisissez un pair synchronis\u00e9 dans la liste ou saisissez un UID. Les utilisateurs list\u00e9s pourront r\u00e9cup\u00e9rer ce partage de maison.");

                    foreach (var uid in _housingShareAllowedIndividuals.ToArray())
                    {
                        using (ImRaii.PushId("housingShareUid" + uid))
                        {
                            ImGui.AlignTextToFramePadding();
                            ImGui.BulletText(FormatPairLabel(uid));
                            ImGui.SameLine();
                            if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Remove")))
                            {
                                _housingShareAllowedIndividuals.Remove(uid);
                            }
                        }
                    }

                    // Visibility: Allowed syncshells
                    DrawHousingShareSyncshellDropdown();
                    ImGui.SameLine();
                    ImGui.SetNextItemWidth(220f);
                    if (ImGui.InputTextWithHint("##housingShareSyncshellInput", "GID ou alias", ref _housingShareSyncshellInput, 32))
                    {
                        _housingShareSyncshellDropdownSelection = string.Empty;
                    }
                    ImGui.SameLine();
                    var normalizedSyncshell = NormalizeSyncshellCandidate(_housingShareSyncshellInput);
                    using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedSyncshell)
                        || _housingShareAllowedSyncshells.Any(p => string.Equals(p, normalizedSyncshell, StringComparison.OrdinalIgnoreCase))))
                    {
                        if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##housingSyncshell"))
                        {
                            _housingShareAllowedSyncshells.Add(normalizedSyncshell);
                            _housingShareSyncshellInput = string.Empty;
                            _housingShareSyncshellDropdownSelection = string.Empty;
                        }
                    }
                    ImGui.SameLine();
                    ImGui.TextUnformatted("Syncshell \u00e0 ajouter");
                    _uiSharedService.DrawHelpText("S\u00e9lectionnez une syncshell synchronis\u00e9e ou saisissez un identifiant. Les syncshells list\u00e9es auront acc\u00e8s au partage.");

                    foreach (var shell in _housingShareAllowedSyncshells.ToArray())
                    {
                        using (ImRaii.PushId("housingShareShell" + shell))
                        {
                            ImGui.AlignTextToFramePadding();
                            ImGui.BulletText(FormatSyncshellLabel(shell));
                            ImGui.SameLine();
                            if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Remove")))
                            {
                                _housingShareAllowedSyncshells.Remove(shell);
                            }
                        }
                    }
                }

                ImGuiHelpers.ScaledDummy(3);

                ToggleSwitch.Draw(Loc.Get("HousingShare.DisableSourceAfterPublish"), ref _housingShareDisableSourceMods);
                _uiSharedService.DrawHelpText(Loc.Get("HousingShare.DisableSourceAfterPublish.Help"));

                ImGuiHelpers.ScaledDummy(3);

                using (ImRaii.Disabled(!isInHousingEditMode || housingShareManager.IsBusy))
                {
                    if (CapsuleButton.Draw(Loc.Get("HousingShare.PublishButton"), FontAwesomeIcon.Upload))
                    {
                        var individuals = _housingShareToAll
                            ? _pairManager.DirectPairs.Select(p => p.UserData.UID).ToList()
                            : new List<string>(_housingShareAllowedIndividuals);
                        var syncshells = _housingShareToAll
                            ? _pairManager.Groups.Values.Select(g => g.GID).ToList()
                            : new List<string>(_housingShareAllowedSyncshells);
                        _ = housingShareManager.PublishAsync(currentLocation, _housingShareDescription, individuals, syncshells, _housingShareDisableSourceMods);
                        _housingShareDescription = string.Empty;
                        _housingShareDisableSourceMods = false;
                        _housingShareToAll = true;
                        _housingShareAllowedIndividuals.Clear();
                        _housingShareAllowedSyncshells.Clear();
                        _housingShareIndividualInput = string.Empty;
                        _housingShareSyncshellInput = string.Empty;
                        _housingShareIndividualDropdownSelection = string.Empty;
                        _housingShareSyncshellDropdownSelection = string.Empty;
                    }
                }
            }

            // Applied mods status
            if (housingShareManager.IsApplied)
            {
                ImGuiHelpers.ScaledDummy(5);
                UiSharedService.DistanceSeparator();
                UiSharedService.ColorTextWrapped(Loc.Get("HousingShare.ModsCurrentlyApplied"), ImGuiColors.HealerGreen);
                if (CapsuleButton.Draw(Loc.Get("HousingShare.RemoveMods"), FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive))
                {
                    _ = housingShareManager.RemoveAppliedModsAsync();
                }
            }
        }

        // Own shares list
        UiSharedService.BeginSectionCard(Loc.Get("HousingShare.OwnShares"), FontAwesomeIcon.List);

        if (CapsuleButton.Draw(Loc.Get("HousingShare.Refresh"), FontAwesomeIcon.Sync))
        {
            _ = housingShareManager.RefreshAsync();
        }

        ImGuiHelpers.ScaledDummy(3);

        if (housingShareManager.OwnShares.Count == 0)
        {
            ImGui.TextDisabled(Loc.Get("HousingShare.NoOwnShares"));
        }
        else if (ImGui.BeginTable("housing-own-shares", 5, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter))
        {
            ImGui.TableSetupColumn(Loc.Get("HousingShare.Description"));
            ImGui.TableSetupColumn(Loc.Get("HousingShare.Location"));
            ImGui.TableSetupColumn(Loc.Get("HousingShare.CreatedAt"));
            ImGui.TableSetupColumn("Acc\u00e8s");
            ImGui.TableSetupColumn(Loc.Get("HousingShare.Actions"), ImGuiTableColumnFlags.WidthFixed,
                ActionColumnWidth(Loc.Get("HousingScenario.Edit"), Loc.Get("HousingShare.Delete")));
            ImGui.TableHeadersRow();

            foreach (var entry in housingShareManager.OwnShares)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(string.IsNullOrEmpty(entry.Description) ? entry.Id.ToString("D", CultureInfo.InvariantCulture) : entry.Description);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"S{entry.Location.ServerId} W{entry.Location.WardId} H{entry.Location.HouseId}");

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));

                // Access column
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingScenario.AccessSummary"), entry.AllowedIndividuals.Count, entry.AllowedSyncshells.Count));
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    if (entry.AllowedIndividuals.Count > 0)
                    {
                        ImGui.TextUnformatted("UID autoris\u00e9s:");
                        foreach (var uid in entry.AllowedIndividuals)
                            ImGui.BulletText(FormatUidWithName(uid));
                    }
                    else
                    {
                        ImGui.TextDisabled("Aucun UID autoris\u00e9");
                    }
                    ImGui.Separator();
                    if (entry.AllowedSyncshells.Count > 0)
                    {
                        ImGui.TextUnformatted("Syncshells autoris\u00e9es:");
                        foreach (var gid in entry.AllowedSyncshells)
                            ImGui.BulletText(FormatSyncshellLabel(gid));
                    }
                    else
                    {
                        ImGui.TextDisabled("Aucune syncshell autoris\u00e9e");
                    }
                    ImGui.EndTooltip();
                }

                // Actions column
                ImGui.TableNextColumn();
                using (ImRaii.PushId("housingShare" + entry.Id))
                {
                    if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Edit")))
                    {
                        if (_housingShareEditingId == entry.Id)
                        {
                            _housingShareEditingId = null;
                        }
                        else
                        {
                            _housingShareEditingId = entry.Id;
                            _housingShareEditDescription = entry.Description;
                            _housingShareEditAllowedIndividuals.Clear();
                            _housingShareEditAllowedIndividuals.AddRange(entry.AllowedIndividuals);
                            _housingShareEditAllowedSyncshells.Clear();
                            _housingShareEditAllowedSyncshells.AddRange(entry.AllowedSyncshells);
                            
                            var allUids = new HashSet<string>(_pairManager.DirectPairs.Select(p => p.UserData.UID), StringComparer.OrdinalIgnoreCase);
                            var allGids = new HashSet<string>(_pairManager.Groups.Values.Select(g => g.GID), StringComparer.OrdinalIgnoreCase);
                            
                            _housingShareEditToAll = allUids.SetEquals(entry.AllowedIndividuals) && allGids.SetEquals(entry.AllowedSyncshells);
                            _housingShareEditIndividualInput = string.Empty;
                            _housingShareEditSyncshellInput = string.Empty;
                            _housingShareEditIndividualDropdownSelection = string.Empty;
                            _housingShareEditSyncshellDropdownSelection = string.Empty;
                        }
                    }
                    CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(Loc.Get("HousingShare.Delete")));
                    if (CapsuleButton.DrawInline(Loc.Get("HousingShare.Delete"), role: CapsuleButtonRole.Destructive))
                    {
                        _ = housingShareManager.DeleteAsync(entry.Id);
                        if (_housingShareEditingId == entry.Id) _housingShareEditingId = null;
                    }
                }
            }

            ImGui.EndTable();
        }

        // Inline edit section
        if (_housingShareEditingId != null)
        {
            var editEntry = housingShareManager.OwnShares.FirstOrDefault(s => s.Id == _housingShareEditingId);
            if (editEntry != null)
            {
                DrawHousingShareEditSection(housingShareManager, editEntry);
            }
            else
            {
                _housingShareEditingId = null;
            }
        }
    }

    private void DrawHousingShareEditSection(HousingShareManager housingShareManager, API.Dto.HousingShare.HousingShareEntryDto entry)
    {
        UiSharedService.BeginSectionCard($"Modifier le partage : {(string.IsNullOrEmpty(entry.Description) ? entry.Id.ToString("D", CultureInfo.InvariantCulture) : entry.Description)}", FontAwesomeIcon.Edit);

        ImGui.SetNextItemWidth(300);
        ImGui.InputTextWithHint("##housingShareEditDesc", Loc.Get("HousingShare.Description"), ref _housingShareEditDescription, 128);

        ImGuiHelpers.ScaledDummy(3);

        // Visibilité : checkbox tout partager
        ToggleSwitch.Draw("Partager à tous mes paires et syncshells##edit", ref _housingShareEditToAll);

        if (!_housingShareEditToAll)
        {
            // Edit: Allowed individuals
            DrawHousingShareEditIndividualDropdown();
            ImGui.SameLine();
            ImGui.SetNextItemWidth(220f);
            if (ImGui.InputTextWithHint("##housingShareEditUidInput", "UID ou vanity", ref _housingShareEditIndividualInput, 32))
            {
                _housingShareEditIndividualDropdownSelection = string.Empty;
            }
            ImGui.SameLine();
            var normalizedUid = NormalizeUidCandidate(_housingShareEditIndividualInput);
            using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedUid)
                || _housingShareEditAllowedIndividuals.Any(p => string.Equals(p, normalizedUid, StringComparison.OrdinalIgnoreCase))))
            {
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##housingEditUid"))
                {
                    _housingShareEditAllowedIndividuals.Add(normalizedUid);
                    _housingShareEditIndividualInput = string.Empty;
                    _housingShareEditIndividualDropdownSelection = string.Empty;
                }
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(Loc.Get("HousingScenario.UidToAdd"));

            foreach (var uid in _housingShareEditAllowedIndividuals.ToArray())
            {
                using (ImRaii.PushId("housingShareEditUid" + uid))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.BulletText(FormatPairLabel(uid));
                    ImGui.SameLine();
                    if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Remove")))
                    {
                        _housingShareEditAllowedIndividuals.Remove(uid);
                    }
                }
            }

            // Edit: Allowed syncshells
            DrawHousingShareEditSyncshellDropdown();
            ImGui.SameLine();
            ImGui.SetNextItemWidth(220f);
            if (ImGui.InputTextWithHint("##housingShareEditSyncshellInput", "GID ou alias", ref _housingShareEditSyncshellInput, 32))
            {
                _housingShareEditSyncshellDropdownSelection = string.Empty;
            }
            ImGui.SameLine();
            var normalizedSyncshell = NormalizeSyncshellCandidate(_housingShareEditSyncshellInput);
            using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedSyncshell)
                || _housingShareEditAllowedSyncshells.Any(p => string.Equals(p, normalizedSyncshell, StringComparison.OrdinalIgnoreCase))))
            {
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##housingEditSyncshell"))
                {
                    _housingShareEditAllowedSyncshells.Add(normalizedSyncshell);
                    _housingShareEditSyncshellInput = string.Empty;
                    _housingShareEditSyncshellDropdownSelection = string.Empty;
                }
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(Loc.Get("HousingScenario.SyncshellToAdd"));

            foreach (var shell in _housingShareEditAllowedSyncshells.ToArray())
            {
                using (ImRaii.PushId("housingShareEditShell" + shell))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.BulletText(FormatSyncshellLabel(shell));
                    ImGui.SameLine();
                    if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Remove")))
                    {
                        _housingShareEditAllowedSyncshells.Remove(shell);
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(3);

        if (DrawHubFormFooter(null, Loc.Get("Common.Cancel"), Loc.Get("HousingScenario.Save"), FontAwesomeIcon.Save,
            !housingShareManager.IsBusy, null, out bool cancelled))
        {
            var editIndividuals = _housingShareEditToAll
                ? _pairManager.DirectPairs.Select(p => p.UserData.UID).ToList()
                : new List<string>(_housingShareEditAllowedIndividuals);
            var editSyncshells = _housingShareEditToAll
                ? _pairManager.Groups.Values.Select(g => g.GID).ToList()
                : new List<string>(_housingShareEditAllowedSyncshells);
            _ = housingShareManager.UpdateVisibilityAsync(entry.Id, _housingShareEditDescription, editIndividuals, editSyncshells);
            _housingShareEditingId = null;
        }
        else if (cancelled)
        {
            _housingShareEditingId = null;
        }
    }

    private void DrawHousingShareIndividualDropdown()
    {
        ImGui.SetNextItemWidth(220f);
        var previewSource = string.IsNullOrEmpty(_housingShareIndividualDropdownSelection)
            ? _housingShareIndividualInput
            : _housingShareIndividualDropdownSelection;
        var previewLabel = string.IsNullOrEmpty(previewSource)
            ? "S\u00e9lectionner un pair synchronis\u00e9..."
            : FormatPairLabel(previewSource);

        using var combo = UiSharedService.Combo("##housingShareUidDropdown", previewLabel, ImGuiComboFlags.None);
        if (!combo) return;

        foreach (var pair in _pairManager.DirectPairs
            .OrderBy(p => p.GetNoteOrName() ?? p.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase))
        {
            var normalized = pair.UserData.UID;
            var display = FormatPairLabel(normalized);
            bool selected = string.Equals(normalized, _housingShareIndividualDropdownSelection, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(display, selected))
            {
                _housingShareIndividualDropdownSelection = normalized;
                _housingShareIndividualInput = normalized;
            }
        }
    }

    private void DrawHousingShareSyncshellDropdown()
    {
        ImGui.SetNextItemWidth(220f);
        var previewSource = string.IsNullOrEmpty(_housingShareSyncshellDropdownSelection)
            ? _housingShareSyncshellInput
            : _housingShareSyncshellDropdownSelection;
        var previewLabel = string.IsNullOrEmpty(previewSource)
            ? "S\u00e9lectionner une syncshell..."
            : FormatSyncshellLabel(previewSource);

        using var combo = UiSharedService.Combo("##housingShareSyncshellDropdown", previewLabel, ImGuiComboFlags.None);
        if (!combo) return;

        foreach (var group in _pairManager.Groups.Values
            .OrderBy(g => _serverConfigurationManager.GetNoteForGid(g.GID) ?? g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase))
        {
            var gid = group.GID;
            var display = FormatSyncshellLabel(gid);
            bool selected = string.Equals(gid, _housingShareSyncshellDropdownSelection, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(display, selected))
            {
                _housingShareSyncshellDropdownSelection = gid;
                _housingShareSyncshellInput = gid;
            }
        }
    }

    private void DrawHousingShareEditIndividualDropdown()
    {
        ImGui.SetNextItemWidth(220f);
        var previewSource = string.IsNullOrEmpty(_housingShareEditIndividualDropdownSelection)
            ? _housingShareEditIndividualInput
            : _housingShareEditIndividualDropdownSelection;
        var previewLabel = string.IsNullOrEmpty(previewSource)
            ? "S\u00e9lectionner un pair synchronis\u00e9..."
            : FormatPairLabel(previewSource);

        using var combo = UiSharedService.Combo("##housingShareEditUidDropdown", previewLabel, ImGuiComboFlags.None);
        if (!combo) return;

        foreach (var pair in _pairManager.DirectPairs
            .OrderBy(p => p.GetNoteOrName() ?? p.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase))
        {
            var normalized = pair.UserData.UID;
            var display = FormatPairLabel(normalized);
            bool selected = string.Equals(normalized, _housingShareEditIndividualDropdownSelection, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(display, selected))
            {
                _housingShareEditIndividualDropdownSelection = normalized;
                _housingShareEditIndividualInput = normalized;
            }
        }
    }

    private void DrawHousingShareEditSyncshellDropdown()
    {
        ImGui.SetNextItemWidth(220f);
        var previewSource = string.IsNullOrEmpty(_housingShareEditSyncshellDropdownSelection)
            ? _housingShareEditSyncshellInput
            : _housingShareEditSyncshellDropdownSelection;
        var previewLabel = string.IsNullOrEmpty(previewSource)
            ? "S\u00e9lectionner une syncshell..."
            : FormatSyncshellLabel(previewSource);

        using var combo = UiSharedService.Combo("##housingShareEditSyncshellDropdown", previewLabel, ImGuiComboFlags.None);
        if (!combo) return;

        foreach (var group in _pairManager.Groups.Values
            .OrderBy(g => _serverConfigurationManager.GetNoteForGid(g.GID) ?? g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase))
        {
            var gid = group.GID;
            var display = FormatSyncshellLabel(gid);
            bool selected = string.Equals(gid, _housingShareEditSyncshellDropdownSelection, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(display, selected))
            {
                _housingShareEditSyncshellDropdownSelection = gid;
                _housingShareEditSyncshellInput = gid;
            }
        }
    }

    private void DrawHousingScenarioSection()
    {
        UiSharedService.BeginSectionCard(Loc.Get("HousingScenario.Title"), FontAwesomeIcon.Users);

        ImGuiHelpers.ScaledDummy(5);

        var scenarioManager = _housingScenarioManager;
        if (scenarioManager == null || _housingNpcScenarioService == null) return;

        // Init au premier affichage
        if (!_housingScenarioInitialized && !scenarioManager.IsBusy)
        {
            _housingScenarioInitialized = true;
            RefreshLocalScenarios();
            _ = scenarioManager.RefreshAsync();
        }

        if (scenarioManager.IsBusy)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("HousingScenario.OperationInProgress"), ImGuiColors.DalamudYellow);
        }
        if (!string.IsNullOrEmpty(scenarioManager.LastError))
        {
            UiSharedService.ColorTextWrapped(scenarioManager.LastError!, ImGuiColors.DalamudRed);
        }
        else if (!string.IsNullOrEmpty(scenarioManager.LastSuccess))
        {
            UiSharedService.ColorTextWrapped(scenarioManager.LastSuccess!, ImGuiColors.HealerGreen);
        }

        ImGuiHelpers.ScaledDummy(5);

        var currentLocation = _housingLocationPoll.Poll(_logger);
        bool isInsideHouse = currentLocation.HouseId != 0;

        if (!isInsideHouse)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("HousingScenario.NotInHousing"), ImGuiColors.DalamudGrey3);
        }
        else
        {
            ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture,
                Loc.Get("HousingScenario.CurrentLocation"),
                currentLocation.ServerId, currentLocation.WardId, currentLocation.HouseId));
            ImGuiHelpers.ScaledDummy(3);
            
            bool isDelegateHere = scenarioManager.EditableSharesHere.Count > 0;
            bool hasPermissions = _dalamudUtilService.OwnsCurrentHouse() || isDelegateHere;
            if (!hasPermissions)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1.0f, 0.5f, 0.2f, 1.0f));
                ImGui.TextWrapped(Loc.Get("HousingScenario.NotOwner"));
                ImGui.PopStyleColor();
                ImGuiHelpers.ScaledDummy(3);
            }
            else if (isDelegateHere && !_dalamudUtilService.OwnsCurrentHouse())
            {
                ImGui.TextColored(ImGuiColors.HealerGreen, Loc.Get("HousingScenario.DelegateHere"));
                ImGuiHelpers.ScaledDummy(3);
            }
            
            RefreshLocalScenarios();

            using (ImRaii.Disabled(!hasPermissions))
            {
                if (CapsuleButton.Draw(Loc.Get("HousingScenario.OpenEditor"), FontAwesomeIcon.Users))
                    Mediator.Publish(new UiToggleMessage(typeof(HousingNpcSceneEditorUi)));

                ImGuiHelpers.ScaledDummy(3);

                DrawHousingScenarioPublishForm(scenarioManager, currentLocation);
            }
        }

        // État scénario appliqué (côté visiteur)
        if (scenarioManager.IsApplied)
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DistanceSeparator();
            UiSharedService.ColorTextWrapped(Loc.Get("HousingScenario.AppliedNotice"), ImGuiColors.HealerGreen);
            if (CapsuleButton.Draw(Loc.Get("HousingScenario.RemoveManually"), FontAwesomeIcon.Trash, CapsuleButtonRole.Destructive))
            {
                _ = scenarioManager.RemoveAppliedAsync();
            }
        }

        // Mes scénarios partagés
        UiSharedService.BeginSectionCard(Loc.Get("HousingScenario.OwnSharesTitle"), FontAwesomeIcon.List);

        if (CapsuleButton.Draw(Loc.Get("HousingScenario.Refresh"), FontAwesomeIcon.Sync))
        {
            RefreshLocalScenarios();
            _ = scenarioManager.RefreshAsync();
        }
        ImGuiHelpers.ScaledDummy(3);

        DrawHousingScenarioOwnSharesTable(scenarioManager);

        if (scenarioManager.DelegationQuerySupported)
        {
            UiSharedService.BeginSectionCard(Loc.Get("HousingScenario.DelegatedTitle"), FontAwesomeIcon.UserShield);
            ImGui.TextWrapped(Loc.Get("HousingScenario.DelegatedHelp"));
            ImGuiHelpers.ScaledDummy(3);

            DrawHousingScenarioDelegatedTable(scenarioManager);
        }

        // Edit modal
        if (_housingScenarioEditingId != null)
        {
            var entry = scenarioManager.OwnShares.FirstOrDefault(s => s.Id == _housingScenarioEditingId);
            if (entry != null)
            {
                DrawHousingScenarioEditSection(scenarioManager, entry);
            }
            else
            {
                _housingScenarioEditingId = null;
            }
        }
    }

    private void RefreshLocalScenarios()
    {
        _localScenes = _housingNpcScenarioService?.ScenesForCurrentRoom() ?? new();
    }

    private void DrawHousingScenarioPublishForm(HousingScenarioManager scenarioManager, API.Dto.CharaData.LocationInfo currentLocation)
    {
        if (CapsuleButton.Draw(Loc.Get("HousingScenario.RefreshList"), FontAwesomeIcon.Sync))
            RefreshLocalScenarios();
        ImGuiHelpers.ScaledDummy(3);
        
        var matching = _localScenes;

        if (matching.Count == 0)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("HousingScenario.NoneMatching"), ImGuiColors.DalamudGrey3);
            return;
        }

        var selectedInfo = matching.FirstOrDefault(s => string.Equals(s.Id, _housingScenarioSelectedId, StringComparison.Ordinal));
        if (selectedInfo == null)
        {
            selectedInfo = matching[0];
            _housingScenarioSelectedId = selectedInfo.Id;
        }

        ImGui.SetNextItemWidth(360f);
        using (var combo = UiSharedService.Combo("##scenarioPick", FormatScenarioLabel(selectedInfo)))
        {
            if (combo)
            {
                foreach (var s in matching)
                {
                    bool isSelected = string.Equals(s.Id, _housingScenarioSelectedId, StringComparison.Ordinal);
                    if (ImGui.Selectable(FormatScenarioLabel(s), isSelected))
                    {
                        _housingScenarioSelectedId = s.Id;
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(3);

        ImGui.SetNextItemWidth(360);
        ImGui.InputTextWithHint("##scenarioDescription", Loc.Get("HousingScenario.DescriptionHint"), ref _housingScenarioDescription, 128);

        ImGuiHelpers.ScaledDummy(3);

        ToggleSwitch.Draw(Loc.Get("HousingScenario.ShareToAll") + "##scenario", ref _housingScenarioToAll);

        if (!_housingScenarioToAll)
        {
            DrawHousingScenarioIndividualDropdown();
            ImGui.SameLine();
            ImGui.SetNextItemWidth(220f);
            if (ImGui.InputTextWithHint("##scenarioUidInput", Loc.Get("HousingScenario.UidHint"), ref _housingScenarioIndividualInput, 32))
            {
                _housingScenarioIndividualDropdownSelection = string.Empty;
            }
            ImGui.SameLine();
            var normalizedUid = NormalizeUidCandidate(_housingScenarioIndividualInput);
            using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedUid)
                || _housingScenarioAllowedIndividuals.Any(p => string.Equals(p, normalizedUid, StringComparison.OrdinalIgnoreCase))))
            {
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##scenarioUid"))
                {
                    _housingScenarioAllowedIndividuals.Add(normalizedUid);
                    _housingScenarioIndividualInput = string.Empty;
                    _housingScenarioIndividualDropdownSelection = string.Empty;
                }
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(Loc.Get("HousingScenario.UidToAdd"));

            foreach (var uid in _housingScenarioAllowedIndividuals.ToArray())
            {
                using (ImRaii.PushId("scenarioUid" + uid))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.BulletText(FormatPairLabel(uid));
                    ImGui.SameLine();
                    if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Remove")))
                    {
                        _housingScenarioAllowedIndividuals.Remove(uid);
                    }
                }
            }

            DrawHousingScenarioSyncshellDropdown();
            ImGui.SameLine();
            ImGui.SetNextItemWidth(220f);
            if (ImGui.InputTextWithHint("##scenarioSyncshellInput", Loc.Get("HousingScenario.SyncshellHint"), ref _housingScenarioSyncshellInput, 32))
            {
                _housingScenarioSyncshellDropdownSelection = string.Empty;
            }
            ImGui.SameLine();
            var normalizedSyncshell = NormalizeSyncshellCandidate(_housingScenarioSyncshellInput);
            using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedSyncshell)
                || _housingScenarioAllowedSyncshells.Any(p => string.Equals(p, normalizedSyncshell, StringComparison.OrdinalIgnoreCase))))
            {
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##scenarioSyncshell"))
                {
                    _housingScenarioAllowedSyncshells.Add(normalizedSyncshell);
                    _housingScenarioSyncshellInput = string.Empty;
                    _housingScenarioSyncshellDropdownSelection = string.Empty;
                }
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(Loc.Get("HousingScenario.SyncshellToAdd"));

            foreach (var shell in _housingScenarioAllowedSyncshells.ToArray())
            {
                using (ImRaii.PushId("scenarioShell" + shell))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.BulletText(FormatSyncshellLabel(shell));
                    ImGui.SameLine();
                    if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Remove")))
                    {
                        _housingScenarioAllowedSyncshells.Remove(shell);
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(3);

        using (ImRaii.Disabled(scenarioManager.IsBusy))
        {
            if (CapsuleButton.Draw(Loc.Get("HousingScenario.Publish"), FontAwesomeIcon.Upload))
            {
                var individuals = _housingScenarioToAll
                    ? _pairManager.DirectPairs.Select(p => p.UserData.UID).ToList()
                    : new List<string>(_housingScenarioAllowedIndividuals);
                var syncshells = _housingScenarioToAll
                    ? _pairManager.Groups.Values.Select(g => g.GID).ToList()
                    : new List<string>(_housingScenarioAllowedSyncshells);

                _ = scenarioManager.PublishAsync(currentLocation, selectedInfo, _housingScenarioDescription, individuals, syncshells);

                _housingScenarioDescription = string.Empty;
                _housingScenarioToAll = true;
                _housingScenarioAllowedIndividuals.Clear();
                _housingScenarioAllowedSyncshells.Clear();
                _housingScenarioIndividualInput = string.Empty;
                _housingScenarioSyncshellInput = string.Empty;
                _housingScenarioIndividualDropdownSelection = string.Empty;
                _housingScenarioSyncshellDropdownSelection = string.Empty;
            }
        }
    }

    private static void DrawHousingScenarioDelegatedTable(HousingScenarioManager scenarioManager)
    {
        if (scenarioManager.DelegatedToMe.Count == 0)
        {
            ImGui.TextDisabled(Loc.Get("HousingScenario.NoDelegated"));
            return;
        }

        if (!ImGui.BeginTable("scenario-delegated", 4, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter))
            return;

        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColDescription"));
        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColOwner"));
        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColLocation"));
        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColUpdated"));
        ImGui.TableHeadersRow();

        foreach (var entry in scenarioManager.DelegatedToMe)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(string.IsNullOrWhiteSpace(entry.Description)
                ? entry.Id.ToString("D", CultureInfo.InvariantCulture)
                : entry.Description);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(string.IsNullOrWhiteSpace(entry.OwnerAlias) ? entry.OwnerUid : entry.OwnerAlias);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"S{entry.Location.ServerId} W{entry.Location.WardId} H{entry.Location.HouseId}");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Loc.Get("HousingScenario.DelegatedGoThereTip"));

            ImGui.TableNextColumn();
            var updated = entry.UpdatedUtc ?? entry.CreatedUtc;
            ImGui.TextUnformatted(updated.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        }

        ImGui.EndTable();
    }

    private void DrawHousingScenarioOwnSharesTable(HousingScenarioManager scenarioManager)
    {
        if (scenarioManager.OwnShares.Count == 0)
        {
            ImGui.TextDisabled(Loc.Get("HousingScenario.NoOwnShares"));
            return;
        }

        var currentHome = _housingNpcScenarioService?.CurrentLocation;
        if (currentHome != null && !_dalamudUtilService.OwnsCurrentHouse()) currentHome = null;
        bool canRepublish = currentHome is { } home && scenarioManager.OwnShares.Any(share => !LocationEquals(home, share.Location));

        if (!ImGui.BeginTable("scenario-own-shares", 5, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter))
            return;

        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColDescription"));
        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColLocation"));
        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColCreated"));
        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColAccess"));
        ImGui.TableSetupColumn(Loc.Get("HousingScenario.ColActions"), ImGuiTableColumnFlags.WidthFixed, canRepublish
            ? ActionColumnWidth(Loc.Get("HousingScenario.Edit"), Loc.Get("HousingScenario.Delete"), Loc.Get("HousingScenario.RepublishHere"))
            : ActionColumnWidth(Loc.Get("HousingScenario.Edit"), Loc.Get("HousingScenario.Delete")));
        ImGui.TableHeadersRow();

        foreach (var entry in scenarioManager.OwnShares)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(string.IsNullOrEmpty(entry.Description) ? entry.Id.ToString("D", CultureInfo.InvariantCulture) : entry.Description);

            ImGui.TableNextColumn();
            bool isOrphan = _housingOwnershipService?.IsLikelyOrphan(entry.Location) ?? false;
            if (isOrphan)
            {
                ImGui.TextColored(ImGuiColors.DalamudYellow, $"S{entry.Location.ServerId} W{entry.Location.WardId} H{entry.Location.HouseId}");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(Loc.Get("HousingScenario.OrphanShareTip"));
            }
            else
            {
                ImGui.TextUnformatted($"S{entry.Location.ServerId} W{entry.Location.WardId} H{entry.Location.HouseId}");
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingScenario.AccessSummary"), entry.AllowedIndividuals.Count, entry.AllowedSyncshells.Count));
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                if (entry.AllowedIndividuals.Count > 0)
                {
                    ImGui.TextUnformatted(Loc.Get("HousingScenario.AllowedUids"));
                    foreach (var uid in entry.AllowedIndividuals)
                        ImGui.BulletText(FormatUidWithName(uid));
                }
                else
                {
                    ImGui.TextDisabled(Loc.Get("HousingScenario.NoAllowedUid"));
                }
                ImGui.Separator();
                if (entry.AllowedSyncshells.Count > 0)
                {
                    ImGui.TextUnformatted(Loc.Get("HousingScenario.AllowedSyncshells"));
                    foreach (var gid in entry.AllowedSyncshells)
                        ImGui.BulletText(FormatSyncshellLabel(gid));
                }
                else
                {
                    ImGui.TextDisabled(Loc.Get("HousingScenario.NoAllowedSyncshell"));
                }
                ImGui.EndTooltip();
            }

            ImGui.TableNextColumn();
            using (ImRaii.PushId("scenarioShare" + entry.Id))
            {
                if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Edit")))
                {
                    if (_housingScenarioEditingId == entry.Id)
                    {
                        _housingScenarioEditingId = null;
                    }
                    else
                    {
                        _housingScenarioEditingId = entry.Id;
                        _housingScenarioEditDescription = entry.Description;
                        _housingScenarioEditAllowedIndividuals.Clear();
                        _housingScenarioEditAllowedIndividuals.AddRange(entry.AllowedIndividuals);
                        _housingScenarioEditAllowedEditors.Clear();
                        _housingScenarioEditAllowedEditors.AddRange(entry.AllowedEditors);
                        _housingScenarioEditEditorInput = string.Empty;
                        _housingScenarioEditAllowedSyncshells.Clear();
                        _housingScenarioEditAllowedSyncshells.AddRange(entry.AllowedSyncshells);

                        var allUids = new HashSet<string>(_pairManager.DirectPairs.Select(p => p.UserData.UID), StringComparer.OrdinalIgnoreCase);
                        var allGids = new HashSet<string>(_pairManager.Groups.Values.Select(g => g.GID), StringComparer.OrdinalIgnoreCase);
                        _housingScenarioEditToAll = allUids.SetEquals(entry.AllowedIndividuals) && allGids.SetEquals(entry.AllowedSyncshells);
                        _housingScenarioEditIndividualInput = string.Empty;
                        _housingScenarioEditSyncshellInput = string.Empty;
                        _housingScenarioEditIndividualDropdownSelection = string.Empty;
                        _housingScenarioEditSyncshellDropdownSelection = string.Empty;
                    }
                }
                CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(Loc.Get("HousingScenario.Delete")));
                if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Delete"), role: CapsuleButtonRole.Destructive))
                {
                    _ = scenarioManager.DeleteAsync(entry.Id);
                    if (_housingScenarioEditingId == entry.Id) _housingScenarioEditingId = null;
                }

                // La localisation d'un partage est immuable côté serveur : après un déménagement,
                // la seule issue est de republier le contenu à la nouvelle adresse.
                if (currentHome is { } here && !LocationEquals(here, entry.Location))
                {
                    CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(Loc.Get("HousingScenario.RepublishHere")));
                    using (ImRaii.Disabled(scenarioManager.IsBusy || !UiSharedService.CtrlPressed()))
                    {
                        if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.RepublishHere")))
                        {
                            _ = scenarioManager.RepublishAtAsync(entry.Id, here);
                            if (_housingScenarioEditingId == entry.Id) _housingScenarioEditingId = null;
                        }
                    }
                    UiSharedService.AttachToolTip(Loc.Get("HousingScenario.RepublishHereTip"));
                }
            }
        }

        ImGui.EndTable();
    }

    private static bool LocationEquals(API.Dto.CharaData.LocationInfo a, API.Dto.CharaData.LocationInfo b)
        => a.ServerId == b.ServerId && a.TerritoryId == b.TerritoryId && a.DivisionId == b.DivisionId
           && a.WardId == b.WardId && a.HouseId == b.HouseId && a.RoomId == b.RoomId;

    private void DrawHousingScenarioEditSection(HousingScenarioManager scenarioManager, HousingScenarioEntryDto entry)
    {
        UiSharedService.BeginSectionCard($"Modifier : {(string.IsNullOrEmpty(entry.Description) ? entry.Id.ToString("D", CultureInfo.InvariantCulture) : entry.Description)}", FontAwesomeIcon.Edit);

        ImGui.SetNextItemWidth(300);
        ImGui.InputTextWithHint("##scenarioEditDesc", Loc.Get("HousingScenario.ColDescription"), ref _housingScenarioEditDescription, 128);

        ImGuiHelpers.ScaledDummy(3);
        ToggleSwitch.Draw(Loc.Get("HousingScenario.ShareToAll") + "##scenarioEdit", ref _housingScenarioEditToAll);

        if (!_housingScenarioEditToAll)
        {
            DrawHousingScenarioEditIndividualDropdown();
            ImGui.SameLine();
            ImGui.SetNextItemWidth(220f);
            if (ImGui.InputTextWithHint("##scenarioEditUidInput", Loc.Get("HousingScenario.UidHint"), ref _housingScenarioEditIndividualInput, 32))
            {
                _housingScenarioEditIndividualDropdownSelection = string.Empty;
            }
            ImGui.SameLine();
            var normalizedUid = NormalizeUidCandidate(_housingScenarioEditIndividualInput);
            using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedUid)
                || _housingScenarioEditAllowedIndividuals.Any(p => string.Equals(p, normalizedUid, StringComparison.OrdinalIgnoreCase))))
            {
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##scenarioEditUid"))
                {
                    _housingScenarioEditAllowedIndividuals.Add(normalizedUid);
                    _housingScenarioEditIndividualInput = string.Empty;
                    _housingScenarioEditIndividualDropdownSelection = string.Empty;
                }
            }

            foreach (var uid in _housingScenarioEditAllowedIndividuals.ToArray())
            {
                using (ImRaii.PushId("scenarioEditUid" + uid))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.BulletText(FormatPairLabel(uid));
                    ImGui.SameLine();
                    if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Remove")))
                    {
                        _housingScenarioEditAllowedIndividuals.Remove(uid);
                    }
                }
            }

            DrawHousingScenarioEditSyncshellDropdown();
            ImGui.SameLine();
            ImGui.SetNextItemWidth(220f);
            if (ImGui.InputTextWithHint("##scenarioEditSyncshellInput", Loc.Get("HousingScenario.SyncshellHint"), ref _housingScenarioEditSyncshellInput, 32))
            {
                _housingScenarioEditSyncshellDropdownSelection = string.Empty;
            }
            ImGui.SameLine();
            var normalizedSyncshell = NormalizeSyncshellCandidate(_housingScenarioEditSyncshellInput);
            using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedSyncshell)
                || _housingScenarioEditAllowedSyncshells.Any(p => string.Equals(p, normalizedSyncshell, StringComparison.OrdinalIgnoreCase))))
            {
                if (CapsuleButton.DrawInline(Loc.Get("CharaDataHub.Mcdf.Share.Add") + "##scenarioEditSyncshell"))
                {
                    _housingScenarioEditAllowedSyncshells.Add(normalizedSyncshell);
                    _housingScenarioEditSyncshellInput = string.Empty;
                    _housingScenarioEditSyncshellDropdownSelection = string.Empty;
                }
            }

            foreach (var shell in _housingScenarioEditAllowedSyncshells.ToArray())
            {
                using (ImRaii.PushId("scenarioEditShell" + shell))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.BulletText(FormatSyncshellLabel(shell));
                    ImGui.SameLine();
                    if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Remove")))
                    {
                        _housingScenarioEditAllowedSyncshells.Remove(shell);
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(3);
        ImGui.Separator();
        ImGui.TextUnformatted(Loc.Get("HousingScenario.Editors.Header"));
        UiSharedService.ColorTextWrapped(Loc.Get("HousingScenario.Editors.Help"), ImGuiColors.DalamudGrey2);

        DrawPairPicker("scenarioEditorDropdown", _housingScenarioEditEditorInput, _housingScenarioEditAllowedEditors,
            uid => _housingScenarioEditEditorInput = uid);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220f);
        ImGui.InputTextWithHint("##scenarioEditorInput", Loc.Get("HousingScenario.Editors.Hint"), ref _housingScenarioEditEditorInput, 32);
        ImGui.SameLine();
        var normalizedEditor = NormalizeUidCandidate(_housingScenarioEditEditorInput);
        using (ImRaii.Disabled(string.IsNullOrEmpty(normalizedEditor)
            || _housingScenarioEditAllowedEditors.Any(p => string.Equals(p, normalizedEditor, StringComparison.OrdinalIgnoreCase))))
        {
            if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Editors.Add") + "##scenarioEditor"))
            {
                _housingScenarioEditAllowedEditors.Add(normalizedEditor);
                _housingScenarioEditEditorInput = string.Empty;
            }
        }

        if (_housingScenarioEditAllowedEditors.Count == 0)
        {
            UiSharedService.ColorTextWrapped(Loc.Get("HousingScenario.Editors.None"), ImGuiColors.DalamudGrey2);
        }
        else
        {
            foreach (var uid in _housingScenarioEditAllowedEditors.ToArray())
            {
                using (ImRaii.PushId("scenarioEditor" + uid))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.BulletText(FormatPairLabel(uid));
                    ImGui.SameLine();
                    if (CapsuleButton.DrawInline(Loc.Get("HousingScenario.Editors.Remove")))
                    {
                        _housingScenarioEditAllowedEditors.Remove(uid);
                    }
                }
            }
        }

        ImGuiHelpers.ScaledDummy(3);
        if (DrawHubFormFooter(null, Loc.Get("Common.Cancel"), Loc.Get("HousingScenario.Save"), FontAwesomeIcon.Save,
            !scenarioManager.IsBusy, null, out bool cancelled))
        {
            var editIndividuals = _housingScenarioEditToAll
                ? _pairManager.DirectPairs.Select(p => p.UserData.UID).ToList()
                : new List<string>(_housingScenarioEditAllowedIndividuals);
            var editSyncshells = _housingScenarioEditToAll
                ? _pairManager.Groups.Values.Select(g => g.GID).ToList()
                : new List<string>(_housingScenarioEditAllowedSyncshells);
            _ = scenarioManager.UpdateVisibilityAsync(entry.Id, _housingScenarioEditDescription, editIndividuals, editSyncshells,
                new List<string>(_housingScenarioEditAllowedEditors));
            _housingScenarioEditingId = null;
        }
        else if (cancelled)
        {
            _housingScenarioEditingId = null;
        }
    }

    /// <summary>
    /// Sélecteur de paire commun aux listes de cet écran : visibilité et délégation. Filtre sur tout
    /// ce par quoi on désigne quelqu'un, parce qu'on délègue à un surnom, pas à un UID qu'on retient.
    /// </summary>
    /// <param name="id">Identifiant ImGui du sélecteur, qui porte aussi son état de recherche.</param>
    /// <param name="currentValue">Valeur retenue, affichée en aperçu.</param>
    /// <param name="alreadyChosen">Paires déjà dans la liste : montrées, mais non sélectionnables.</param>
    /// <param name="onPick">Appelé avec l'UID choisi.</param>
    private void DrawPairPicker(string id, string currentValue, IReadOnlyCollection<string> alreadyChosen, Action<string> onPick)
    {
        ImGui.SetNextItemWidth(220f);
        var previewLabel = string.IsNullOrEmpty(currentValue)
            ? Loc.Get("HousingScenario.SelectPair")
            : FormatPairLabel(currentValue);

        using var combo = UiSharedService.Combo("##" + id, previewLabel, ImGuiComboFlags.HeightLarge);
        if (!combo) return;

        var search = _pairPickerSearch.TryGetValue(id, out var stored) ? stored : string.Empty;
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.InputTextWithHint("##" + id + "Search", Loc.Get("HousingScenario.Editors.Search"), ref search, 64))
            _pairPickerSearch[id] = search;
        ImGui.Separator();

        var matches = _pairManager.DirectPairs
            .Where(p => MatchesPairSearch(p, search))
            .OrderBy(p => p.GetNoteOrName() ?? p.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 0)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingScenario.Editors.NoMatch"));
            return;
        }

        foreach (var pair in matches)
        {
            var uid = pair.UserData.UID;
            bool already = alreadyChosen.Any(e => string.Equals(e, uid, StringComparison.OrdinalIgnoreCase));

            using (ImRaii.Disabled(already))
            {
                var label = already
                    ? $"{FormatPairLabel(uid)}  ({Loc.Get("HousingScenario.Editors.AlreadyAllowed")})"
                    : FormatPairLabel(uid);
                if (ImGui.Selectable(label + "##" + id + uid, string.Equals(uid, currentValue, StringComparison.OrdinalIgnoreCase)))
                {
                    onPick(uid);
                    _pairPickerSearch[id] = string.Empty;
                }
            }
        }
    }

    /// <summary>Recherche sur tout ce par quoi on désigne une paire : UID, alias, note, nom en jeu.</summary>
    private static bool MatchesPairSearch(PlayerData.Pairs.Pair pair, string search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;

        var needle = search.Trim();
        bool Contains(string? value) =>
            !string.IsNullOrEmpty(value) && value.Contains(needle, StringComparison.OrdinalIgnoreCase);

        return Contains(pair.UserData.UID)
            || Contains(pair.UserData.Alias)
            || Contains(pair.GetNote())
            || Contains(pair.PlayerName);
    }

    private void DrawHousingScenarioIndividualDropdown()
    {
        var current = string.IsNullOrEmpty(_housingScenarioIndividualDropdownSelection)
            ? _housingScenarioIndividualInput
            : _housingScenarioIndividualDropdownSelection;

        DrawPairPicker("scenarioUidDropdown", current, _housingScenarioAllowedIndividuals, uid =>
        {
            _housingScenarioIndividualDropdownSelection = uid;
            _housingScenarioIndividualInput = uid;
        });
    }

    private void DrawHousingScenarioSyncshellDropdown()
    {
        ImGui.SetNextItemWidth(220f);
        var previewSource = string.IsNullOrEmpty(_housingScenarioSyncshellDropdownSelection)
            ? _housingScenarioSyncshellInput
            : _housingScenarioSyncshellDropdownSelection;
        var previewLabel = string.IsNullOrEmpty(previewSource)
            ? "Sélectionner une syncshell..."
            : FormatSyncshellLabel(previewSource);

        using var combo = UiSharedService.Combo("##scenarioSyncshellDropdown", previewLabel, ImGuiComboFlags.None);
        if (!combo) return;

        foreach (var group in _pairManager.Groups.Values
            .OrderBy(g => _serverConfigurationManager.GetNoteForGid(g.GID) ?? g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase))
        {
            var gid = group.GID;
            var display = FormatSyncshellLabel(gid);
            bool selected = string.Equals(gid, _housingScenarioSyncshellDropdownSelection, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(display, selected))
            {
                _housingScenarioSyncshellDropdownSelection = gid;
                _housingScenarioSyncshellInput = gid;
            }
        }
    }

    private void DrawHousingScenarioEditIndividualDropdown()
    {
        var current = string.IsNullOrEmpty(_housingScenarioEditIndividualDropdownSelection)
            ? _housingScenarioEditIndividualInput
            : _housingScenarioEditIndividualDropdownSelection;

        DrawPairPicker("scenarioEditUidDropdown", current, _housingScenarioEditAllowedIndividuals, uid =>
        {
            _housingScenarioEditIndividualDropdownSelection = uid;
            _housingScenarioEditIndividualInput = uid;
        });
    }

    private void DrawHousingScenarioEditSyncshellDropdown()
    {
        ImGui.SetNextItemWidth(220f);
        var previewSource = string.IsNullOrEmpty(_housingScenarioEditSyncshellDropdownSelection)
            ? _housingScenarioEditSyncshellInput
            : _housingScenarioEditSyncshellDropdownSelection;
        var previewLabel = string.IsNullOrEmpty(previewSource)
            ? "Sélectionner une syncshell..."
            : FormatSyncshellLabel(previewSource);

        using var combo = UiSharedService.Combo("##scenarioEditSyncshellDropdown", previewLabel, ImGuiComboFlags.None);
        if (!combo) return;

        foreach (var group in _pairManager.Groups.Values
            .OrderBy(g => _serverConfigurationManager.GetNoteForGid(g.GID) ?? g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase))
        {
            var gid = group.GID;
            var display = FormatSyncshellLabel(gid);
            bool selected = string.Equals(gid, _housingScenarioEditSyncshellDropdownSelection, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(display, selected))
            {
                _housingScenarioEditSyncshellDropdownSelection = gid;
                _housingScenarioEditSyncshellInput = gid;
            }
        }
    }

    private static string FormatScenarioLabel(HousingNpcScenario scene)
        => $"{scene.Title}  ({scene.Entries.Count} PNJ)";
}
