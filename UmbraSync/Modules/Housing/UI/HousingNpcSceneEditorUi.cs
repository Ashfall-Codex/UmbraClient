using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.UI;
using UmbraSync.UI.Components;
using NpcPoseCatalog = UmbraSync.Modules.Housing.Services.NpcPoseCatalog;

namespace UmbraSync.Modules.Housing.UI;

public sealed class HousingNpcSceneEditorUi : WindowMediatorSubscriberBase
{
    private const string WindowId = "HousingNpcSceneEditor";
    private const long DecorSaveDelayMs = 500;

    private readonly HousingNpcScenarioService _service;
    private readonly DecorNpcService _decorNpcs;
    private readonly HousingScenarioManager _scenarioManager;
    private readonly PlaceManager _places;
    private readonly UiSharedService _uiShared;
    private readonly IDataManager _dataManager;
    private readonly ITextureProvider _textureProvider;
    private readonly NpcPoseCatalog _poseCatalog;
    private string _selectedSceneId = string.Empty;
    private string _emoteFilter = string.Empty;
    private List<(ushort Id, string Name, uint Icon)>? _emotes;
    private List<(ushort Id, string Key)>? _timelines;
    private string _timelineFilter = string.Empty;
    private readonly HashSet<uint> _badIcons = new();
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal); 
    private readonly Dictionary<string, int> _addActionKind = new(StringComparer.Ordinal);
    private IReadOnlyList<(string Path, string Title)>? _arrList;
    private List<(Guid Id, string Name)>? _glamourerDesigns;
    private string _glamourerFilter = string.Empty;
    private bool _loadingDesigns;
    private string _replaceAppearanceEntryId = string.Empty;
    private bool _designPopupRequested;
    private string _decorSourceFile = string.Empty;
    private string _decorUnsavedSceneId = string.Empty;
    private long _decorChangedAt;
    private long _decorEditTimestamp;
    private bool _decorPreviewStale;
    private bool _focusRequested;
    private Task _decorBegin = Task.CompletedTask;
    private Task _decorAdd = Task.CompletedTask;

    public HousingNpcSceneEditorUi(ILogger<HousingNpcSceneEditorUi> logger, MareMediator mediator,
        HousingNpcScenarioService service, DecorNpcService decorNpcs, HousingScenarioManager scenarioManager, PlaceManager places, UiSharedService uiShared,
        IDataManager dataManager, ITextureProvider textureProvider, NpcPoseCatalog poseCatalog,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, $"{Loc.Get("HousingNpc.Editor.Title")}###{WindowId}", performanceCollectorService)
    {
        _service = service;
        _decorNpcs = decorNpcs;
        _scenarioManager = scenarioManager;
        _places = places;
        _uiShared = uiShared;
        _dataManager = dataManager;
        _textureProvider = textureProvider;
        _poseCatalog = poseCatalog;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(460, 360),
            MaximumSize = new Vector2(950, 1300),
        };
        Mediator.Subscribe<OpenDecorNpcEditorMessage>(this, (msg) => OpenDecor(msg.SourceFile, msg.Title));
        Mediator.Subscribe<OpenHousingNpcEditorMessage>(this, (msg) => OpenHousing(msg.SceneId));
    }

    public bool IsDecorMode => _decorSourceFile.Length > 0;

    public HousingNpcScenario? PlaceableDecorScene
        => _decorNpcs.IsEditedSceneHere ? CurrentDecorScene() : null;

    public override void PreDraw()
    {
        base.PreDraw();
        if (!_focusRequested) return;

        _focusRequested = false;
        ImGui.SetNextWindowCollapsed(false);
        ImGui.SetNextWindowFocus();
    }

    public override void OnOpen()
    {
        base.OnOpen();
        _service.IsEditorOpen = true;
    }

    public override void OnClose()
    {
        _service.IsEditorOpen = false;
        LeaveDecor();
        base.OnClose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _service.IsEditorOpen = false;
            try
            {
                LeaveDecor();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Fermeture de l'édition du décor incomplète");
            }
        }
        base.Dispose(disposing);
    }

    protected override void DrawInternal()
    {
        if (IsDecorMode) DrawDecorEditor();
        else DrawHousingEditor();
    }

    private void OpenDecor(string sourceFile, string title)
    {
        if (string.IsNullOrWhiteSpace(sourceFile)) return;

        SaveDecorChanges();
        _decorSourceFile = sourceFile;
        _decorPreviewStale = false;
        _service.SelectedEntryId = string.Empty;
        _decorBegin = RunSafeAsync(() => _decorNpcs.BeginEditAsync(sourceFile, title));
        WindowName = $"{Loc.Get("DecorNpc.Editor.Title")}###{WindowId}";
        IsOpen = true;
        _focusRequested = true;
    }

    private void OpenHousing(string? sceneId)
    {
        if (sceneId is { Length: > 0 }) _selectedSceneId = sceneId;
        if (!IsDecorMode && sceneId == null)
        {
            Toggle();
            return;
        }

        LeaveDecor();
        IsOpen = true;
        _focusRequested = true;
    }

    private void LeaveDecor()
    {
        if (!IsDecorMode) return;

        SaveDecorChanges();
        _decorSourceFile = string.Empty;
        _decorPreviewStale = false;
        _service.SelectedEntryId = string.Empty;
        _ = RunSafeAsync(_decorNpcs.EndEditAsync);
        WindowName = $"{Loc.Get("HousingNpc.Editor.Title")}###{WindowId}";
    }

    private HousingNpcScenario? CurrentDecorScene()
    {
        if (!IsDecorMode) return null;
        bool ready = _decorBegin.IsCompleted
            || string.Equals(_decorNpcs.EditedSourceFile, _decorSourceFile, StringComparison.OrdinalIgnoreCase);
        return ready ? _decorNpcs.EditedScene : null;
    }

    private async Task RunSafeAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Action de l'éditeur de PNJ échouée");
        }
    }

    private Task RunInBackgroundAsync(Func<Task> action) => RunSafeAsync(() => Task.Run(action));

    private void MarkDecorChanged(string sceneId)
    {
        _decorUnsavedSceneId = sceneId;
        _decorChangedAt = Environment.TickCount64;
        _decorEditTimestamp = StageShareManager.EditTimestamp;
        _decorPreviewStale = true;
    }

    private void SaveDecorChanges()
    {
        if (_decorUnsavedSceneId.Length == 0) return;

        string sceneId = _decorUnsavedSceneId;
        long editedAt = _decorEditTimestamp;
        _decorUnsavedSceneId = string.Empty;
        _ = RunSafeAsync(() => Task.Run(() => _service.PersistScene(sceneId, changedAt: editedAt)));
    }

    private void DrawDecorEditor()
    {
        var scene = CurrentDecorScene();
        bool here = _decorNpcs.IsEditedSceneHere;
        string? placementBlocked = here ? null : Loc.Get("DecorNpc.Editor.Elsewhere");

        DrawDecorHeader(scene, placementBlocked);

        if (scene == null)
        {
            UiSharedService.ColorTextWrapped(
                Loc.Get(_decorBegin.IsCompleted ? "DecorNpc.Editor.Unavailable" : "DecorNpc.Editor.Opening"), ImGuiColors.DalamudGrey);
            return;
        }

        if (_uiShared.StagehandRequirement is { } missing)
        {
            UiSharedService.DrawNotice(missing, ImGuiColors.DalamudGrey, FontAwesomeIcon.InfoCircle);
            ImGuiHelpers.ScaledDummy(4f);
        }
        if (placementBlocked != null)
        {
            UiSharedService.DrawNotice(placementBlocked, ImGuiColors.DalamudYellow);
            ImGuiHelpers.ScaledDummy(4f);
        }

        var edit = new SceneEdit(scene, IsDecor: true, placementBlocked ?? DecorAddBlockedReason(scene), placementBlocked);
        DrawCaptureButtons(edit);
        ImGuiHelpers.ScaledDummy(4f);

        if (scene.Entries.Count == 0)
            UiSharedService.ColorTextWrapped(Loc.Get("DecorNpc.Editor.Empty"), ImGuiColors.DalamudGrey);

        bool dirty = DrawNpcCards(edit, out string? entryToRemove);
        if (dirty) MarkDecorChanged(scene.Id);
        if (entryToRemove != null)
        {
            _ = RunInBackgroundAsync(() => _service.RemoveEntryAsync(scene.Id, entryToRemove));
            return;
        }

        if (scene.Entries.Count > 0)
        {
            ImGui.Separator();
            if (_uiShared.IconTextButton(FontAwesomeIcon.Check, Loc.Get("HousingNpc.Editor.Apply")))
            {
                bool changed = _decorUnsavedSceneId.Length > 0;
                _decorUnsavedSceneId = string.Empty;
                _decorPreviewStale = false;
                _ = RunInBackgroundAsync(() => _service.PersistAndRefreshAsync(scene.Id, changed));
            }
            if (_decorPreviewStale && here)
            {
                ImGui.SameLine();
                ImGui.TextColored(ImGuiColors.DalamudYellow, Loc.Get("HousingNpc.Editor.Unsaved"));
            }
        }

        if (!ImGui.IsAnyItemActive() && Environment.TickCount64 - _decorChangedAt >= DecorSaveDelayMs)
            SaveDecorChanges();
    }

    private void DrawDecorHeader(HousingNpcScenario? scene, string? placementBlocked)
    {
        string? count = scene == null ? null : Loc.Get("DecorNpc.Editor.Count", scene.Entries.Count, StageNpcLimits.MaxPublished);
        string title = string.IsNullOrWhiteSpace(_decorNpcs.EditedTitle) ? Loc.Get("DecorNpc.Editor.Title") : _decorNpcs.EditedTitle;
        float titleWidth = ImGui.GetContentRegionAvail().X - 40f * ImGuiHelpers.GlobalScale;
        if (count != null) titleWidth -= ImGui.CalcTextSize(count).X;
        UiSharedService.DrawCardTitle(FontAwesomeIcon.Cubes, UiSharedService.TruncateToWidth(title, titleWidth),
            trailing: count, trailingTooltip: Loc.Get("DecorNpc.Editor.LimitReached", StageNpcLimits.MaxPublished) + "\n" + CrowdedWarning);

        string backLabel = Loc.Get("DecorNpc.Editor.BackToHousing");
        if (scene != null)
        {
            DrawMoveAllButton(scene, placementBlocked);
            CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(backLabel, FontAwesomeIcon.Home));
        }
        if (CapsuleButton.Draw(backLabel, FontAwesomeIcon.Home)) LeaveDecor();
        UiSharedService.AttachToolTip(Loc.Get("DecorNpc.Editor.BackToHousing.Tooltip"));

        if (scene != null)
            UiSharedService.ColorTextWrapped(Loc.Get("DecorNpc.Editor.StagehandHint"), ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(4f);
    }

    private void DrawMoveAllButton(HousingNpcScenario scene, string? placementBlocked)
    {
        string? blocked = placementBlocked ?? (scene.Entries.Count == 0 ? Loc.Get("DecorNpc.Editor.MoveAll.Empty") : null);
        bool moving = string.Equals(_service.SelectedEntryId, HousingNpcScenarioService.WholeSceneSelection, StringComparison.Ordinal);
        if (moving && blocked != null)
        {
            _service.SelectedEntryId = string.Empty;
            moving = false;
        }

        string label = Loc.Get(moving ? "DecorNpc.Editor.MoveAll.Done" : "DecorNpc.Editor.MoveAll");
        using (ImRaii.Disabled(blocked != null))
        {
            if (CapsuleButton.Draw(label + "##moveAll", moving ? FontAwesomeIcon.Check : FontAwesomeIcon.ArrowsAlt))
                _service.SelectedEntryId = moving ? string.Empty : HousingNpcScenarioService.WholeSceneSelection;
        }
        UiSharedService.AttachToolTip(blocked ?? Loc.Get("DecorNpc.Editor.MoveAll.Tooltip"));
    }

    private string? DecorAddBlockedReason(HousingNpcScenario scene)
    {
        if (scene.Entries.Count >= StageNpcLimits.MaxPublished)
            return Loc.Get("DecorNpc.Editor.LimitReached", StageNpcLimits.MaxPublished);
        return _decorAdd.IsCompleted ? null : Loc.Get("DecorNpc.Editor.Adding");
    }

    private void AddNpc(SceneEdit edit, Func<Task> add)
    {
        if (!edit.IsDecor)
        {
            if (GroundBlockedReason(edit.Scene) != null) return;
            _ = RunSafeAsync(add);
            return;
        }

        var scene = PlaceableDecorScene;
        if (scene == null || !string.Equals(scene.Id, edit.Scene.Id, StringComparison.Ordinal) || DecorAddBlockedReason(scene) != null) return;
        _decorAdd = RunInBackgroundAsync(add);
    }

    private string? GroundBlockedReason(HousingNpcScenario? scene)
        => scene?.LinkedShareIsDelegated != true && _service.IsOffOwnGround() ? HousingGroundService.PlacementHint : null;

    private void DrawHousingEditor()
    {
        var loc = _service.CurrentLocation;
        if (loc == null)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.EnterHousing"));
            return;
        }

        var l = loc.Value;
        bool outdoor = l.HouseId == 0;
        ImGui.TextColored(ImGuiColors.DalamudGrey, outdoor && PlaceKey.From(l) is { } key
            ? _places.DescribeKey(key)
            : string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingNpc.Editor.RoomInfo"), l.ServerId, l.WardId, l.HouseId, l.DivisionId, l.RoomId));
        ImGui.Separator();

        var scenes = _service.ScenesForCurrentRoom();

        DrawSpawnedSummary(scenes);

        string? groundBlocked = GroundBlockedReason(null);
        if (GuardedButton(groundBlocked, FontAwesomeIcon.Plus, "HousingNpc.Editor.NewScene"))
            _ = RunSafeAsync(() => CreateSceneAsync(Loc.Get("HousingNpc.Editor.NewScene")));
        ImGui.SameLine();
        if (GuardedButton(groundBlocked, FontAwesomeIcon.FileImport, "HousingNpc.Editor.ImportArr", "HousingNpc.Editor.ImportArrTip"))
        {
            _arrList = _service.ListArrScenarios();
            ImGui.OpenPopup("arr-import");
        }
        DrawArrImportPopup();
        ImGuiHelpers.ScaledDummy(4f);

        if (scenes.Count == 0)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.NoScenes"));
            DrawDelegatedShares();
            if (!outdoor) DrawOrphanScenes();
            return;
        }

        if (scenes.All(s => !string.Equals(s.Id, _selectedSceneId, StringComparison.Ordinal)))
            _selectedSceneId = scenes[0].Id;

        bool dirty = false;
        string? sceneToRemove = null;

        foreach (var scene in scenes)
        {
            using var id = ImRaii.PushId("scene-" + scene.Id);

            var enabled = scene.Enabled;
            if (ToggleSwitch.Draw("##enabled", ref enabled)) { scene.Enabled = enabled; dirty = true; }
            UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.SceneToggleTip"));
            ImGui.SameLine();

            bool delegated = scene.LinkedShareIsDelegated && !string.IsNullOrEmpty(scene.LinkedShareId);
            var label = delegated
                ? $"{scene.Title} ({scene.Entries.Count})  •  {Loc.Get("HousingNpc.Editor.DelegatedBadge")}"
                : $"{scene.Title} ({scene.Entries.Count})";

            bool selected = string.Equals(scene.Id, _selectedSceneId, StringComparison.Ordinal);
            if (ImGui.Selectable($"{label}##sel", selected,
                    ImGuiSelectableFlags.None, new Vector2(ImGui.GetContentRegionAvail().X - 30 * ImGuiHelpers.GlobalScale, 0)))
                _selectedSceneId = scene.Id;
            if (delegated) UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.DelegatedBadgeTip"));

            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.DalamudRed))
            {
                if (_uiShared.IconButton(FontAwesomeIcon.Trash) && UiSharedService.CtrlPressed())
                    sceneToRemove = scene.Id;
            }
            UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.DeleteSceneTip"));
        }

        if (sceneToRemove != null) { _ = _service.RemoveSceneAsync(sceneToRemove); return; }

        var current = scenes.FirstOrDefault(s => string.Equals(s.Id, _selectedSceneId, StringComparison.Ordinal));
        if (current == null)
        {
            if (dirty) _ = _service.PersistAndRefreshAsync();
            return;
        }

        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(2f);

        // --- Scène sélectionnée : nom + PNJ ---
        var title = current.Title;
        ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.SceneName"));
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.InputText("##title", ref title, 64)) { current.Title = title; dirty = true; }

        if (current.HiddenByPlace)
        {
            ImGuiHelpers.ScaledDummy(2f);
            UiSharedService.DrawNotice(Loc.Get(outdoor ? "Places.Ui.Npc.HiddenInEditor.Outdoor" : "Places.Ui.Npc.HiddenInEditor"), ImGuiColors.DalamudYellow);
        }

        string? placementBlocked = GroundBlockedReason(current);
        string? placementNotice = placementBlocked ?? (current.LinkedShareIsDelegated ? null : _service.ToleratedNotice());
        if (placementNotice != null)
        {
            ImGuiHelpers.ScaledDummy(2f);
            UiSharedService.DrawNotice(placementNotice, placementBlocked == null ? ImGuiColors.DalamudOrange : ImGuiColors.DalamudYellow);
        }

        var edit = new SceneEdit(current, IsDecor: false, placementBlocked, placementBlocked);

        ImGuiHelpers.ScaledDummy(2f);
        DrawCaptureButtons(edit);

        ImGuiHelpers.ScaledDummy(4f);

        if (current.Entries.Count == 0)
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.NoNpc"));

        dirty |= DrawNpcCards(edit, out string? entryToRemove);

        if (entryToRemove != null) { _ = _service.RemoveEntryAsync(current.Id, entryToRemove); return; }

        ImGui.Separator();
        if (_uiShared.IconTextButton(FontAwesomeIcon.Check, Loc.Get("HousingNpc.Editor.Apply")))
            _ = _service.PersistAndRefreshAsync();
        if (dirty)
        {
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudYellow, Loc.Get("HousingNpc.Editor.Unsaved"));
        }

        if (!string.IsNullOrEmpty(current.LinkedShareId))
        {
            var republishLabel = current.LinkedShareIsDelegated
                ? Loc.Get("HousingNpc.Editor.DelegatedRepublish")
                : Loc.Get("HousingNpc.Editor.OwnRepublish");

            ImGui.SameLine();
            using (ImRaii.Disabled(_scenarioManager.IsBusy || placementBlocked != null))
            {
                if (_uiShared.IconTextButton(FontAwesomeIcon.PaperPlane, republishLabel))
                {
                    _service.PersistScenes();
                    _ = _scenarioManager.RepublishEditedSceneAsync(current);
                }
            }
            UiSharedService.AttachToolTip(placementBlocked ?? Loc.Get(current.LinkedShareIsDelegated
                ? "HousingNpc.Editor.DelegatedRepublishTip"
                : "HousingNpc.Editor.OwnRepublishTip"));

            // Un refus (conflit d'édition, droit retiré) doit se voir ici : c'est le seul endroit où
            // l'on republie, et le hub housing n'est pas forcément ouvert.
            if (!string.IsNullOrEmpty(_scenarioManager.LastError))
            {
                UiSharedService.ColorTextWrapped(_scenarioManager.LastError, _scenarioManager.CanPublishAnyway(current.Id) ? ImGuiColors.DalamudOrange : ImGuiColors.DalamudRed);
                DrawConflictActions(current, placementBlocked);
                if (_scenarioManager.CanPublishAnyway(current.Id) && _scenarioManager.PublishAnyway is { } publishAnyway && !_scenarioManager.IsBusy
                    && _uiShared.IconTextButton(FontAwesomeIcon.ExclamationTriangle, Loc.Get("Places.Ui.Ground.PublishAnyway")))
                {
                    _service.PersistScenes();
                    _ = publishAnyway();
                }
            }
            else if (_scenarioManager.ProgressStatus is { } progress)
                UiSharedService.ColorTextWrapped(progress, ImGuiColors.DalamudGrey);
            else if (_scenarioManager.IsOnlineNewer(current))
            {
                UiSharedService.ColorTextWrapped(Loc.Get("Places.Ui.CoEdit.Copy.Outdated"), ImGuiColors.DalamudYellow);
                DrawRetrieveVersion(current);
            }
            else if (_scenarioManager.LastSuccess is { } success)
                UiSharedService.ColorTextWrapped(success.Message, ImGuiColors.HealerGreen);
        }

        DrawDelegatedShares();
        if (!outdoor) DrawOrphanScenes();
    }
    
    private async Task CreateSceneAsync(string title)
    {
        string? sceneId = await _service.CreateSceneAsync(title).ConfigureAwait(false);
        if (sceneId == null) return;

        _selectedSceneId = sceneId;
        await _places.AttachSceneAsync(sceneId).ConfigureAwait(false);
    }

    private async Task ImportArrSceneAsync(string path)
    {
        string? sceneId = await _service.ImportArrScenarioAsync(path).ConfigureAwait(false);
        if (sceneId == null) return;

        _selectedSceneId = sceneId;
        await _places.AttachSceneAsync(sceneId).ConfigureAwait(false);
    }

    private bool GuardedButton(string? blocked, FontAwesomeIcon icon, string labelKey, string? tooltipKey = null)
    {
        bool clicked;
        using (ImRaii.Disabled(blocked != null))
            clicked = _uiShared.IconTextButton(icon, Loc.Get(labelKey));
        string? tooltip = blocked ?? (tooltipKey == null ? null : Loc.Get(tooltipKey));
        if (tooltip != null) UiSharedService.AttachToolTip(tooltip);
        return clicked;
    }

    private void DrawCaptureButtons(SceneEdit edit)
    {
        string sceneId = edit.Scene.Id;
        if (GuardedButton(edit.AddBlocked, FontAwesomeIcon.User, "HousingNpc.Editor.CaptureSelf", "HousingNpc.Editor.CaptureSelfTip"))
            AddNpc(edit, () => _service.AddFromSelfAsync(sceneId, string.Empty));
        ImGui.SameLine();
        if (GuardedButton(edit.AddBlocked, FontAwesomeIcon.Magic, "HousingNpc.Editor.CaptureSelfLive", "HousingNpc.Editor.CaptureSelfLiveTip"))
            AddNpc(edit, () => _service.AddFromSelfLiveAsync(sceneId, string.Empty));
        ImGui.SameLine();
        if (GuardedButton(edit.AddBlocked, FontAwesomeIcon.Vest, "HousingNpc.Editor.CaptureGlamourer", "HousingNpc.Editor.CaptureGlamourerTip"))
            RequestGlamourerDesigns(string.Empty);
        if (_designPopupRequested)
        {
            _designPopupRequested = false;
            ImGui.OpenPopup("##glamourerDesigns");
        }
        DrawGlamourerDesignPopup(edit);

        if (GuardedButton(edit.AddBlocked, FontAwesomeIcon.FileImport, "HousingNpc.Editor.ImportChara", "HousingNpc.Editor.ImportCharaTip"))
        {
            _uiShared.FileDialogManager.OpenFileDialog(Loc.Get("HousingNpc.Editor.ImportPickFile"), ".chara", (success, paths) =>
            {
                if (!success) return;
                if (paths.FirstOrDefault() is not { } path) return;
                AddNpc(edit, () => _service.AddFromCharaFileAsync(sceneId, path));
            }, 1);
        }
        ImGui.SameLine();
        if (GuardedButton(edit.IsDecor ? edit.PlacementBlocked : null, FontAwesomeIcon.Sync, "HousingNpc.Editor.Refresh"))
        {
            if (edit.IsDecor)
            {
                _decorPreviewStale = false;
                _ = RunInBackgroundAsync(() => _service.RefreshPreviewAsync(sceneId));
            }
            else
            {
                _ = RunSafeAsync(_service.RefreshLocalScenesAsync);
            }
        }
    }

    private void RequestGlamourerDesigns(string replacedEntryId)
    {
        _replaceAppearanceEntryId = replacedEntryId;
        _glamourerFilter = string.Empty;
        _loadingDesigns = true;
        _glamourerDesigns = null;
        _ = RunSafeAsync(LoadGlamourerDesignsAsync);
        _designPopupRequested = true;
    }

    private static string CrowdedWarning => Loc.Get("DecorNpc.Crowded", StageNpcLimits.CrowdedCount);

    private bool DrawNpcCards(SceneEdit edit, out string? entryToRemove)
    {
        var entries = edit.Scene.Entries;
        if (entries.Count >= StageNpcLimits.CrowdedCount)
        {
            UiSharedService.DrawNotice(CrowdedWarning, ImGuiColors.DalamudYellow);
            ImGuiHelpers.ScaledDummy(4f);
        }
        if (entries.Count > 1)
        {
            bool allCollapsed = entries.All(e => _collapsed.Contains(e.Id));
            if (_uiShared.IconTextButton(allCollapsed ? FontAwesomeIcon.ExpandAlt : FontAwesomeIcon.CompressAlt,
                    Loc.Get(allCollapsed ? "HousingNpc.Editor.ExpandAll" : "HousingNpc.Editor.CollapseAll")))
            {
                foreach (var e in entries)
                {
                    if (allCollapsed) _collapsed.Remove(e.Id); else _collapsed.Add(e.Id);
                }
            }
            ImGuiHelpers.ScaledDummy(2f);
        }

        bool dirty = false;
        string? removed = null;
        foreach (var entry in entries)
        {
            using var id = ImRaii.PushId("npc-" + entry.Id);
            UiSharedService.DrawCard($"card-{entry.Id}", () =>
            {
                if (DrawNpcCard(edit, entry, out bool remove)) dirty = true;
                if (remove) removed = entry.Id;
            }, stretchWidth: true);
            ImGuiHelpers.ScaledDummy(3f);
        }

        entryToRemove = removed;
        return dirty;
    }

    private bool DrawNpcCard(SceneEdit edit, HousingNpcEntry entry, out bool remove)
    {
        remove = false;
        bool collapsed = _collapsed.Contains(entry.Id);
        if (_uiShared.IconButton(collapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronDown))
        {
            if (collapsed) _collapsed.Remove(entry.Id); else _collapsed.Add(entry.Id);
            collapsed = !collapsed;
        }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.CollapseTip"));
        ImGui.SameLine();

        // Sélection explicite : ce PNJ devient la cible du gizmo en monde. Bouton toujours
        // visible (indispensable quand la liste est longue) ; le sélectionné est mis en avant.
        bool isSelected = string.Equals(entry.Id, _service.SelectedEntryId, StringComparison.Ordinal);
        using (ImRaii.Disabled(edit.PlacementBlocked != null))
        using (ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.HealerGreen, isSelected))
        {
            if (_uiShared.IconButton(FontAwesomeIcon.LocationCrosshairs))
                _service.SelectedEntryId = isSelected ? string.Empty : entry.Id;
        }
        UiSharedService.AttachToolTip(edit.PlacementBlocked ?? Loc.Get("HousingNpc.Editor.SelectTip"));
        ImGui.SameLine();
        _uiShared.IconText(isSelected ? FontAwesomeIcon.LocationArrow : FontAwesomeIcon.User);
        ImGui.SameLine();
        var name = entry.DisplayName;
        if (collapsed)
        {
            ImGui.TextUnformatted(string.IsNullOrWhiteSpace(name) ? Loc.Get("HousingNpc.Editor.NpcName") : name);
            if (entry.Actions.Count > 0)
            {
                ImGui.SameLine();
                ImGui.TextColored(ImGuiColors.DalamudGrey, string.Format(Loc.Get("HousingNpc.Editor.Sequence"), entry.Actions.Count));
            }
            return false;
        }

        bool dirty = false;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.InputTextWithHint("##name", Loc.Get("HousingNpc.Editor.NpcName"), ref name, 64)) { entry.DisplayName = name; dirty = true; }

        using (ImRaii.Disabled(edit.PlacementBlocked != null))
        {
            var pos = new Vector3(entry.X, entry.Y, entry.Z);
            ImGui.SetNextItemWidth(240 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputFloat3(Loc.Get("HousingNpc.Editor.Position"), ref pos)) { entry.X = pos.X; entry.Y = pos.Y; entry.Z = pos.Z; dirty = true; }

            var rot = entry.Rotation;
            ImGui.SetNextItemWidth(160 * ImGuiHelpers.GlobalScale);
            if (ThemedSlider.Float(Loc.Get("HousingNpc.Editor.Rotation"), ref rot, -3.14159f, 3.14159f, step: 0.0872665f)) { entry.Rotation = rot; dirty = true; }
        }

        var face = entry.FacePlayer;
        if (ToggleSwitch.Draw(Loc.Get("HousingNpc.Editor.FacePlayer"), ref face)) { entry.FacePlayer = face; dirty = true; }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.FacePlayerTip"));

        var hideWeapon = entry.Appearance.HideWeapon;
        if (ToggleSwitch.Draw(Loc.Get("HousingNpc.Editor.HideWeapon"), ref hideWeapon)) { entry.Appearance.HideWeapon = hideWeapon; dirty = true; }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.HideWeaponTip"));

        if (DrawBasePose(entry)) dirty = true;

        if (DrawActions(edit, entry)) dirty = true;

        ImGui.Separator();
        ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.ReplaceAppearance"));
        if (_uiShared.IconTextButton(FontAwesomeIcon.Vest, Loc.Get("HousingNpc.Editor.ReplaceFromDesign")))
            RequestGlamourerDesigns(entry.Id);
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.ReplaceFromDesignTip"));
        ImGui.SameLine();
        if (_uiShared.IconTextButton(FontAwesomeIcon.Magic, Loc.Get("HousingNpc.Editor.ReplaceFromSelfLive")))
            _ = RunSafeAsync(() => _service.ReplaceEntryAppearanceFromSelfAsync(edit.Scene.Id, entry.Id, includeLive: true));
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.ReplaceFromSelfLiveTip"));
        ImGui.SameLine();
        if (_uiShared.IconTextButton(FontAwesomeIcon.User, Loc.Get("HousingNpc.Editor.ReplaceFromSelf")))
            _ = RunSafeAsync(() => _service.ReplaceEntryAppearanceFromSelfAsync(edit.Scene.Id, entry.Id, includeLive: false));
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.ReplaceFromSelfTip"));
        ImGui.SameLine();
        if (_uiShared.IconTextButton(FontAwesomeIcon.FileImport, Loc.Get("HousingNpc.Editor.ReplaceFromChara")))
        {
            // Capturés maintenant : le callback survit à la disparition de la ligne d'UI.
            var sceneId = edit.Scene.Id;
            var targetEntryId = entry.Id;
            _uiShared.FileDialogManager.OpenFileDialog(Loc.Get("HousingNpc.Editor.ImportPickFile"), ".chara", (success, paths) =>
            {
                if (!success) return;
                if (paths.FirstOrDefault() is not { } path) return;
                _ = RunSafeAsync(() => _service.ReplaceEntryAppearanceFromCharaFileAsync(sceneId, targetEntryId, path));
            }, 1);
        }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.ReplaceFromCharaTip"));

        ImGui.Separator();
        if (GuardedButton(edit.PlacementBlocked, FontAwesomeIcon.Crosshairs, "HousingNpc.Editor.PlaceHere"))
            _ = RunInBackgroundAsync(() => _service.MoveEntryToPlayerAsync(edit.Scene.Id, entry.Id));
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.DalamudRed))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Trash, Loc.Get("HousingNpc.Editor.Delete")) && UiSharedService.CtrlPressed())
                remove = true;
        }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.DeleteTip"));
        return dirty;
    }

    private void DrawConflictActions(HousingNpcScenario current, string? blocked)
    {
        if (_scenarioManager.ConflictShareId is not { } conflict) return;
        if (!Guid.TryParseExact(current.LinkedShareId, "N", out var linked) || linked != conflict) return;

        using (ImRaii.Disabled(_scenarioManager.IsBusy || blocked != null))
        using (ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.DalamudOrange))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.ExclamationTriangle, Loc.Get("HousingNpc.Editor.ForceRepublish"))
                && UiSharedService.CtrlPressed())
            {
                _service.PersistScenes();
                _ = _scenarioManager.RepublishEditedSceneAsync(current, overwriteRemote: true);
            }
        }
        UiSharedService.AttachToolTip(blocked ?? Loc.Get("HousingNpc.Editor.ForceRepublishTip"));

        ImGui.SameLine();
        DrawRetrieveVersion(current);
    }

    private void DrawRetrieveVersion(HousingNpcScenario current)
    {
        if (!Guid.TryParseExact(current.LinkedShareId, "N", out var linked)) return;
        using (ImRaii.Disabled(_scenarioManager.IsBusy))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.Download, Loc.Get("Places.Ui.CoEdit.RetrieveVersion")) && UiSharedService.CtrlPressed())
                _ = current.LinkedShareIsDelegated ? _scenarioManager.ImportSharedSceneForEditingAsync(linked) : _scenarioManager.RetrieveOwnSceneAsync(current.Id);
        }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.RetrieveVersionTip"));
    }

    /// <summary>
    /// Scènes appartenant à d'autres joueurs, dont ils nous ont confié la modification. Les
    /// récupérer crée une copie de travail locale, éditable comme n'importe quelle scène.
    /// </summary>
    private void DrawDelegatedShares()
    {
        var editable = _scenarioManager.GetEditableSharesHere();
        if (editable.Count == 0) return;

        ImGuiHelpers.ScaledDummy(6f);
        ImGui.Separator();
        if (!ImGui.CollapsingHeader(Loc.Get("HousingNpc.Editor.DelegatedHeader")))
            return;

        foreach (var share in editable)
        {
            using var id = ImRaii.PushId("delegated-" + share.Id);

            var owner = string.IsNullOrEmpty(share.OwnerAlias) ? share.OwnerUid : share.OwnerAlias;
            using (ImRaii.Disabled(_scenarioManager.IsBusy))
            {
                if (_uiShared.IconTextButton(FontAwesomeIcon.Download, Loc.Get("HousingNpc.Editor.DelegatedImport")))
                    _ = _scenarioManager.ImportSharedSceneForEditingAsync(share.Id);
            }
            UiSharedService.AttachToolTip(string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingNpc.Editor.DelegatedImportTip"), owner));

            ImGui.SameLine();
            ImGui.TextUnformatted(string.IsNullOrWhiteSpace(share.Description) ? owner : $"{share.Description} — {owner}");
        }
    }
    
    private void DrawSpawnedSummary(List<HousingNpcScenario> scenes)
    {
        var (total, shared) = _service.SpawnedCounts;
        int enabledScenes = scenes.Count(s => s.Enabled);

        if (total == 0 && enabledScenes == 0)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.NoneSpawned"));
            UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.NoneSpawnedTip"));
            ImGuiHelpers.ScaledDummy(4f);
            return;
        }

        var summary = shared > 0
            ? string.Format(Loc.Get("HousingNpc.Editor.SpawnedSummaryWithShared"), total, shared)
            : string.Format(Loc.Get("HousingNpc.Editor.SpawnedSummary"), total);
        ImGui.TextColored(total > 0 ? ImGuiColors.DalamudYellow : ImGuiColors.DalamudGrey, summary);
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.SpawnedSummaryTip"));

        using (ImRaii.Disabled(total == 0))
        {
            if (_uiShared.IconTextButton(FontAwesomeIcon.EyeSlash, Loc.Get("HousingNpc.Editor.DespawnVisible")))
                _ = _service.DespawnVisibleAsync();
        }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.DespawnVisibleTip"));

        if (enabledScenes > 0)
        {
            ImGui.SameLine();
            if (_uiShared.IconTextButton(FontAwesomeIcon.PowerOff, Loc.Get("HousingNpc.Editor.DisableAllScenes")))
                _ = _service.SetAllScenesEnabledAsync(false);
            UiSharedService.AttachToolTip(string.Format(Loc.Get("HousingNpc.Editor.DisableAllScenesTip"), enabledScenes));
        }

        ImGuiHelpers.ScaledDummy(4f);
    }

    private void DrawOrphanScenes()
    {
        var orphans = _service.OrphanScenes().Where(s => s.HouseId != 0).ToList();
        if (orphans.Count == 0) return;

        ImGuiHelpers.ScaledDummy(6f);
        ImGui.Separator();
        if (!ImGui.CollapsingHeader(string.Format(Loc.Get("HousingNpc.Editor.OrphanHeader"), orphans.Count)))
            return;

        ImGui.TextWrapped(Loc.Get("HousingNpc.Editor.OrphanHelp"));
        ImGuiHelpers.ScaledDummy(3f);

        foreach (var scene in orphans)
        {
            using var id = ImRaii.PushId("orphan-" + scene.Id);

            var compatible = _service.IsLayoutCompatible(scene);
            bool needsConfirm = compatible != true;

            using (ImRaii.Disabled(needsConfirm && !UiSharedService.CtrlPressed()))
            {
                if (_uiShared.IconTextButton(FontAwesomeIcon.PeopleCarry, Loc.Get("HousingNpc.Editor.OrphanMoveHere")))
                    _ = _places.MoveSceneHereAsync(scene.Id);
            }
            UiSharedService.AttachToolTip(compatible switch
            {
                true => Loc.Get("HousingNpc.Editor.OrphanMoveTipSameLayout"),
                false => Loc.Get("HousingNpc.Editor.OrphanMoveTipOtherLayout"),
                null => Loc.Get("HousingNpc.Editor.OrphanMoveTipUnknownLayout"),
            });

            ImGui.SameLine();
            ImGui.TextUnformatted($"{scene.Title} ({scene.Entries.Count})");
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudGrey,
                string.Format(Loc.Get("HousingNpc.Editor.OrphanOrigin"), scene.ServerId, scene.WardId, scene.HouseId, scene.RoomId));

            if (compatible == false)
            {
                ImGui.SameLine();
                ImGui.TextColored(ImGuiColors.DalamudYellow, Loc.Get("HousingNpc.Editor.OrphanLayoutWarn"));
            }
            else if (compatible == null)
            {
                ImGui.SameLine();
                ImGui.TextColored(ImGuiColors.DalamudGrey3, Loc.Get("HousingNpc.Editor.OrphanLayoutUnknown"));
            }
        }
    }


    private void DrawArrImportPopup()
    {
        using var popup = ImRaii.Popup("arr-import");
        if (!popup) return;

        ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.ImportArrPick"));
        ImGui.Separator();

        if (_arrList == null || _arrList.Count == 0)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.ImportArrEmpty"));
        }
        else
        {
            foreach (var (path, title) in _arrList)
            {
                if (ImGui.Selectable(title + "##" + path))
                {
                    _ = ImportArrSceneAsync(path);
                    ImGui.CloseCurrentPopup();
                }
            }
        }

        ImGui.Separator();
        if (_uiShared.IconTextButton(FontAwesomeIcon.FolderOpen, Loc.Get("HousingNpc.Editor.ImportArrBrowse")))
        {
            ImGui.CloseCurrentPopup();
            _uiShared.FileDialogManager.OpenFileDialog(Loc.Get("HousingNpc.Editor.ImportArrPickFile"), ".json", (success, paths) =>
            {
                if (!success) return;
                if (paths.FirstOrDefault() is not { } p) return;
                _ = ImportArrSceneAsync(p);
            }, 1);
        }
    }


    private async Task LoadGlamourerDesignsAsync()
    {
        try
        {
            var designs = await _service.GetGlamourerDesignsAsync().ConfigureAwait(false);
            _glamourerDesigns = designs;
        }
        finally
        {
            _loadingDesigns = false;
        }
    }

    private void DrawGlamourerDesignPopup(SceneEdit edit)
    {
        using var popup = ImRaii.Popup("##glamourerDesigns");
        if (!popup) return;

        ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.CaptureGlamourerPick"));
        ImGui.Separator();

        ImGui.SetNextItemWidth(280f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##glamourerFilter", Loc.Get("HousingNpc.Editor.Filter"), ref _glamourerFilter, 64);

        if (_loadingDesigns)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.CaptureGlamourerLoading"));
            return;
        }
        if (_glamourerDesigns == null || _glamourerDesigns.Count == 0)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.CaptureGlamourerEmpty"));
            return;
        }

        using var child = ImRaii.Child("##glamourerList", new Vector2(280f * ImGuiHelpers.GlobalScale, 320f * ImGuiHelpers.GlobalScale), true);
        foreach (var (id, name) in _glamourerDesigns)
        {
            if (!string.IsNullOrEmpty(_glamourerFilter)
                && name.IndexOf(_glamourerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            if (ImGui.Selectable(name + "##" + id))
            {
                string sceneId = edit.Scene.Id;
                string replacedEntryId = _replaceAppearanceEntryId;
                if (string.IsNullOrEmpty(replacedEntryId))
                {
                    AddNpc(edit, () => _service.AddFromGlamourerDesignAsync(sceneId, id, name));
                }
                else
                {
                    _ = RunSafeAsync(() => _service.ReplaceEntryAppearanceFromDesignAsync(sceneId, replacedEntryId, id, name));
                    _replaceAppearanceEntryId = string.Empty;
                }
                ImGui.CloseCurrentPopup();
            }
        }
    }

    private bool DrawBasePose(HousingNpcEntry entry)
    {
        var pose = entry.Actions.OfType<NpcEmoteAction>().FirstOrDefault(a => a.StayInPose);
        var picked = DrawEmoteCombo("basepose" + entry.Id, pose?.Emote ?? 0, out var changed,
            Loc.Get("HousingNpc.Editor.BasePose"));
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.BasePoseTip"));

        bool dirty = false;
        if (changed)
        {
            if (picked == 0)
            {
                if (pose != null) { entry.Actions = entry.Actions.Where(a => a != pose).ToList(); dirty = true; }
            }
            else if (pose == null)
            {
                // En tête de séquence : la pose est prise avant tout le reste.
                entry.Actions = [new NpcEmoteAction { Emote = picked, StayInPose = true }, .. entry.Actions];
                dirty = true;
            }
            else
            {
                pose.Emote = picked;
                dirty = true;
            }
        }

        ImGui.SameLine();
        if (DrawPoseVariantCombo(entry)) dirty = true;

        return dirty;
    }

    /// <summary>
    /// Choix de la variante de posture (les poses que /changepose fait défiler). Écrire
    /// <c>EmoteController.CPoseState</c> sur un acteur qu'on a créé ne la change pas — vérifié en
    /// jeu : on passe par l'override d'animation, que <see cref="NpcPoseCatalog"/> résout.
    /// </summary>
    private bool DrawPoseVariantCombo(HousingNpcEntry entry)
    {
        var options = _poseCatalog.Options;
        var current = _poseCatalog.Find(entry.PoseKey);
        var label = current == null
            ? Loc.Get("HousingNpc.Editor.PoseVariantDefault")
            : PoseVariantLabel(current);

        ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
        using var combo = UiSharedService.Combo(Loc.Get("HousingNpc.Editor.PoseVariant") + "##posevar" + entry.Id, label);
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.PoseVariantTip"));
        if (!combo) return false;

        bool changed = false;
        if (ImGui.Selectable(Loc.Get("HousingNpc.Editor.PoseVariantDefault"), current == null) && current != null)
        {
            entry.PoseKey = string.Empty;
            changed = true;
        }

        NpcPoseCatalog.PoseCategory? section = null;
        foreach (var option in options)
        {
            if (section != option.Category)
            {
                ImGui.Separator();
                ImGui.TextColored(ImGuiColors.DalamudGrey, PoseCategoryLabel(option.Category));
                section = option.Category;
            }

            bool selected = string.Equals(entry.PoseKey, option.Key, StringComparison.Ordinal);
            if (ImGui.Selectable(PoseNumberLabel(option) + "##" + option.Key, selected) && !selected)
            {
                entry.PoseKey = option.Key;
                changed = true;
            }
        }

        if (options.Count == 0)
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.PoseVariantEmpty"));

        return changed;
    }

    private static string PoseNumberLabel(NpcPoseCatalog.PoseOption option)
        => string.Format(CultureInfo.CurrentCulture, Loc.Get("HousingNpc.Editor.PoseVariantItem"), option.Number);

    private static string PoseVariantLabel(NpcPoseCatalog.PoseOption option)
        => PoseCategoryLabel(option.Category) + " — " + PoseNumberLabel(option);

    private static string PoseCategoryLabel(NpcPoseCatalog.PoseCategory category) => category switch
    {
        NpcPoseCatalog.PoseCategory.Standing => Loc.Get("HousingNpc.Editor.PoseCatStanding"),
        NpcPoseCatalog.PoseCategory.WeaponDrawn => Loc.Get("HousingNpc.Editor.PoseCatWeaponDrawn"),
        NpcPoseCatalog.PoseCategory.Chair => Loc.Get("HousingNpc.Editor.PoseCatChair"),
        NpcPoseCatalog.PoseCategory.GroundSit => Loc.Get("HousingNpc.Editor.PoseCatGroundSit"),
        NpcPoseCatalog.PoseCategory.Lying => Loc.Get("HousingNpc.Editor.PoseCatLying"),
        _ => "?",
    };

    private bool DrawActions(SceneEdit edit, HousingNpcEntry entry)
    {
        bool changed = false;
        float scale = ImGuiHelpers.GlobalScale;

        var looping = entry.Looping;
        if (ToggleSwitch.Draw(Loc.Get("HousingNpc.Editor.LoopSeq"), ref looping)) { entry.Looping = looping; changed = true; }
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.LoopSeqTip"));
        if (entry.Looping)
        {
            ImGui.SameLine();
            var ld = entry.LoopDelay;
            ImGui.SetNextItemWidth(70 * scale);
            if (ImGui.InputFloat("s##loopdelay", ref ld, 0f, 0f, "%.1f")) { entry.LoopDelay = MathF.Max(0f, ld); changed = true; }
            UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.LoopDelayTip"));
        }

        ImGui.Separator();
        ImGui.TextColored(ImGuiColors.DalamudGrey, string.Format(Loc.Get("HousingNpc.Editor.Sequence"), entry.Actions.Count));

        int moveUp = -1, moveDown = -1, removeAt = -1;
        for (int i = 0; i < entry.Actions.Count; i++)
        {
            var action = entry.Actions[i];
            using var aid = ImRaii.PushId("act" + i);

            var en = action.Enabled;
            if (ToggleSwitch.Draw("##en", ref en)) { action.Enabled = en; changed = true; }
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudGrey, (i + 1) + ".");
            ImGui.SameLine();
            ImGui.TextUnformatted(ActionTypeName(action));
            ImGui.SameLine();
            if (_uiShared.IconButton(FontAwesomeIcon.ArrowUp) && i > 0) moveUp = i;
            ImGui.SameLine();
            if (_uiShared.IconButton(FontAwesomeIcon.ArrowDown) && i < entry.Actions.Count - 1) moveDown = i;
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.DalamudRed))
            {
                if (_uiShared.IconButton(FontAwesomeIcon.Trash)) removeAt = i;
            }

            ImGui.Indent();
            if (DrawActionParams(edit, entry, i, action)) changed = true;
            ImGui.Unindent();
        }

        if (moveUp > 0)
        {
            entry.Actions = Swapped(entry.Actions, moveUp - 1);
            changed = true;
        }
        if (moveDown >= 0 && moveDown < entry.Actions.Count - 1)
        {
            entry.Actions = Swapped(entry.Actions, moveDown);
            changed = true;
        }
        if (removeAt >= 0) { entry.Actions = entry.Actions.Where((_, i) => i != removeAt).ToList(); changed = true; }

        ImGuiHelpers.ScaledDummy(2f);
        if (DrawAddAction(edit, entry)) changed = true;
        return changed;
    }

    private static List<NpcAction> Swapped(List<NpcAction> actions, int index)
    {
        List<NpcAction> swapped = [.. actions];
        (swapped[index], swapped[index + 1]) = (swapped[index + 1], swapped[index]);
        return swapped;
    }

    private bool DrawActionParams(SceneEdit edit, HousingNpcEntry entry, int index, NpcAction action)
    {
        bool changed = false;
        float scale = ImGuiHelpers.GlobalScale;
        switch (action)
        {
            case NpcEmoteAction e:
            {
                var em = DrawEmoteCombo("ae" + index + entry.Id, e.Emote, out var ec);
                if (ec) { e.Emote = em; changed = true; }
                ImGui.SameLine();
                var loop = e.Loop;
                if (ToggleSwitch.Draw(Loc.Get("HousingNpc.Editor.Loop"), ref loop)) { e.Loop = loop; changed = true; }
                UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.LoopTip"));
                ImGui.SameLine();
                var stay = e.StayInPose;
                if (ToggleSwitch.Draw(Loc.Get("HousingNpc.Editor.StayPose"), ref stay)) { e.StayInPose = stay; changed = true; }
                UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.StayPoseTip"));
                ImGui.SameLine();
                var ed = e.Duration;
                ImGui.SetNextItemWidth(70 * scale);
                if (ImGui.InputFloat(Loc.Get("HousingNpc.Editor.EmoteSec"), ref ed, 0f, 0f, "%.1f")) { e.Duration = MathF.Max(0f, ed); changed = true; }
                UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.EmoteSecTip"));
                break;
            }
            case NpcMovementAction m:
            {
                var p = new Vector3(m.X, m.Y, m.Z);
                ImGui.SetNextItemWidth(200 * scale);
                using (ImRaii.Disabled(edit.PlacementBlocked != null))
                {
                    if (ImGui.InputFloat3(Loc.Get("HousingNpc.Editor.Position"), ref p)) { m.X = p.X; m.Y = p.Y; m.Z = p.Z; changed = true; }
                }
                var sp = DrawSpeedCombo("ms" + index, m.Speed, out var sc);
                if (sc) { m.Speed = sp; changed = true; }
                if (m.Speed == NpcMoveSpeed.Custom)
                {
                    ImGui.SameLine();
                    var cs = m.CustomSpeed;
                    ImGui.SetNextItemWidth(70 * scale);
                    if (ImGui.InputFloat("y/s##cs", ref cs, 0f, 0f, "%.1f")) { m.CustomSpeed = MathF.Max(0f, cs); changed = true; }
                }
                break;
            }
            case NpcPathAction path:
            {
                if (GuardedButton(edit.PlacementBlocked, FontAwesomeIcon.MapMarkerAlt, "HousingNpc.Editor.AddWaypoint", "HousingNpc.Editor.AddWaypointTip"))
                    _ = RunInBackgroundAsync(() => _service.AddPathPointAtPlayerAsync(edit.Scene.Id, entry.Id, index, false));
                int rm = -1;
                for (int pi = 0; pi < path.Points.Count; pi++)
                {
                    var pt = path.Points[pi];
                    using var pid = ImRaii.PushId("pt" + pi);
                    ImGui.TextColored(ImGuiColors.DalamudGrey, string.Format(Loc.Get("HousingNpc.Editor.Point"), pi + 1));
                    ImGui.SameLine();
                    var sp = DrawSpeedCombo("ps" + pi, pt.Speed, out var sc);
                    if (sc) { pt.Speed = sp; changed = true; }
                    ImGui.SameLine();
                    using (ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.DalamudRed))
                    {
                        if (_uiShared.IconButton(FontAwesomeIcon.Trash)) rm = pi;
                    }
                }
                if (rm >= 0) { path.Points = path.Points.Where((_, i) => i != rm).ToList(); changed = true; }
                break;
            }
            case NpcRotationAction r:
            {
                var rr = r.TargetRotation;
                ImGui.SetNextItemWidth(160 * scale);
                if (ThemedSlider.Float(Loc.Get("HousingNpc.Editor.Rotation"), ref rr, -3.14159f, 3.14159f, step: 0.0872665f)) { r.TargetRotation = rr; changed = true; }
                ImGui.SameLine();
                if (GuardedButton(edit.PlacementBlocked, FontAwesomeIcon.LocationArrow, "HousingNpc.Editor.UseMyFacing"))
                    _ = RunInBackgroundAsync(() => _service.SetActionRotationToPlayerAsync(edit.Scene.Id, entry.Id, index));
                break;
            }
            case NpcWaitAction w:
            {
                var d = w.Duration;
                ImGui.SetNextItemWidth(80 * scale);
                if (ImGui.InputFloat(Loc.Get("HousingNpc.Editor.WaitSec"), ref d, 0f, 0f, "%.1f")) { w.Duration = MathF.Max(0f, d); changed = true; }
                break;
            }
            case NpcVisibilityAction v:
            {
                var visible = v.Visible;
                if (ToggleSwitch.Draw(Loc.Get("HousingNpc.Editor.Visible"), ref visible)) { v.Visible = visible; changed = true; }
                UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.VisibleTip"));
                break;
            }
            case NpcTimelineAction t:
            {
                var ids = string.Join(", ", t.TimelineIds);
                ImGui.SetNextItemWidth(150 * scale);
                if (ImGui.InputTextWithHint("##tlids", Loc.Get("HousingNpc.Editor.TimelineIdsHint"), ref ids, 64))
                {
                    t.TimelineIds = ids.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => ushort.TryParse(x, out var id) ? id : (ushort)0)
                        .Where(id => id != 0)
                        .ToList();
                    changed = true;
                }
                UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.TimelineIdsTip"));

                ImGui.SameLine();
                var addTimeline = DrawTimelinePicker("tl" + index + entry.Id);
                if (addTimeline != 0) { t.TimelineIds = [.. t.TimelineIds, addTimeline]; changed = true; }

                ImGui.SameLine();
                var td = t.Duration;
                ImGui.SetNextItemWidth(80 * scale);
                if (ImGui.InputFloat(Loc.Get("HousingNpc.Editor.WaitSec"), ref td, 0f, 0f, "%.1f")) { t.Duration = MathF.Max(0f, td); changed = true; }
                break;
            }
            case NpcSyncAction:
                ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.SyncHelp"));
                break;
        }
        return changed;
    }

    private bool DrawAddAction(SceneEdit edit, HousingNpcEntry entry)
    {
        bool changed = false;
        if (!_addActionKind.TryGetValue(entry.Id, out int kind)) kind = 0;
        string[] names =
        {
            Loc.Get("HousingNpc.Editor.ActEmote"), Loc.Get("HousingNpc.Editor.ActMove"),
            Loc.Get("HousingNpc.Editor.ActPath"), Loc.Get("HousingNpc.Editor.ActRotation"),
            Loc.Get("HousingNpc.Editor.ActWait"), Loc.Get("HousingNpc.Editor.ActIdle"),
            Loc.Get("HousingNpc.Editor.ActVisibility"), Loc.Get("HousingNpc.Editor.ActTimeline"),
            Loc.Get("HousingNpc.Editor.ActSync"),
        };
        ImGui.SetNextItemWidth(150 * ImGuiHelpers.GlobalScale);
        if (UiSharedService.Combo("##addkind", ref kind, names, names.Length)) _addActionKind[entry.Id] = kind;
        ImGui.SameLine();
        if (GuardedButton(kind == 1 ? edit.PlacementBlocked : null, FontAwesomeIcon.Plus, "HousingNpc.Editor.AddAction"))
        {
            switch (kind)
            {
                case 0: entry.Actions = [.. entry.Actions, new NpcEmoteAction()]; changed = true; break;
                case 1: _ = RunInBackgroundAsync(() => _service.AddMovementAtPlayerAsync(edit.Scene.Id, entry.Id, false)); break;
                case 2: entry.Actions = [.. entry.Actions, new NpcPathAction()]; changed = true; break;
                case 3: entry.Actions = [.. entry.Actions, new NpcRotationAction { TargetRotation = entry.Rotation }]; changed = true; break;
                case 4: entry.Actions = [.. entry.Actions, new NpcWaitAction { Duration = 1f }]; changed = true; break;
                case 5: entry.Actions = [.. entry.Actions, new NpcIdleAction()]; changed = true; break;
                case 6: entry.Actions = [.. entry.Actions, new NpcVisibilityAction()]; changed = true; break;
                case 7: entry.Actions = [.. entry.Actions, new NpcTimelineAction()]; changed = true; break;
                case 8: entry.Actions = [.. entry.Actions, new NpcSyncAction()]; changed = true; break;
            }
        }
        return changed;
    }

    private static NpcMoveSpeed DrawSpeedCombo(string id, NpcMoveSpeed current, out bool changed)
    {
        changed = false;
        var result = current;
        ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
        if (UiSharedService.BeginCombo("##spd" + id, SpeedName(current)))
        {
            foreach (var s in new[] { NpcMoveSpeed.Walk, NpcMoveSpeed.Run, NpcMoveSpeed.Custom })
            {
                if (ImGui.Selectable(SpeedName(s), s == current)) { result = s; changed = true; }
            }
            UiSharedService.EndCombo();
        }
        return result;
    }

    private static string SpeedName(NpcMoveSpeed s) => s switch
    {
        NpcMoveSpeed.Run => Loc.Get("HousingNpc.Editor.SpeedRun"),
        NpcMoveSpeed.Custom => Loc.Get("HousingNpc.Editor.SpeedCustom"),
        _ => Loc.Get("HousingNpc.Editor.SpeedWalk"),
    };

    private static string ActionTypeName(NpcAction a) => a switch
    {
        NpcEmoteAction => Loc.Get("HousingNpc.Editor.ActEmote"),
        NpcMovementAction => Loc.Get("HousingNpc.Editor.ActMove"),
        NpcPathAction => Loc.Get("HousingNpc.Editor.ActPath"),
        NpcRotationAction => Loc.Get("HousingNpc.Editor.ActRotation"),
        NpcWaitAction => Loc.Get("HousingNpc.Editor.ActWait"),
        NpcIdleAction => Loc.Get("HousingNpc.Editor.ActIdle"),
        NpcVisibilityAction => Loc.Get("HousingNpc.Editor.ActVisibility"),
        NpcTimelineAction => Loc.Get("HousingNpc.Editor.ActTimeline"),
        NpcSyncAction => Loc.Get("HousingNpc.Editor.ActSync"),
        _ => "?",
    };

    private List<(ushort Id, string Name, uint Icon)> Emotes()
    {
        if (_emotes != null) return _emotes;
        var list = new List<(ushort, string, uint)> { ((ushort)0, Loc.Get("HousingNpc.Editor.EmoteNone"), 0u) };
        try
        {
            foreach (var e in _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>())
            {
                var name = e.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(name) || name.All(c => c is '-' or ' ')) continue;
                if (e.RowId == 0 || e.RowId > ushort.MaxValue) continue;
                list.Add(((ushort)e.RowId, name, e.Icon));
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Chargement de la feuille Emote échoué"); }

        DisambiguateEmoteNames(list);
        _emotes = list;
        return _emotes;
    }

    private void DisambiguateEmoteNames(List<(ushort Id, string Name, uint Icon)> list)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, name, _) in list)
            seen[name] = seen.GetValueOrDefault(name) + 1;

        for (int i = 0; i < list.Count; i++)
        {
            var (id, name, icon) = list[i];
            if (id == 0 || seen.GetValueOrDefault(name) <= 1) continue;
            list[i] = (id, $"{name} ({EmoteCommandOrId(id)})", icon);
        }
    }

    private string EmoteCommandOrId(ushort emoteId)
    {
        try
        {
            var command = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>()
                .GetRowOrDefault(emoteId)?.TextCommand.ValueNullable?.Command.ExtractText();
            if (!string.IsNullOrWhiteSpace(command)) return command;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Commande de texte introuvable pour l'émote {Emote}", emoteId);
        }
        return emoteId.ToString(CultureInfo.InvariantCulture);
    }

    private List<(ushort Id, string Key)> Timelines()
    {
        if (_timelines != null) return _timelines;
        var list = new List<(ushort, string)>();
        try
        {
            foreach (var t in _dataManager.GetExcelSheet<Lumina.Excel.Sheets.ActionTimeline>())
            {
                if (t.RowId == 0 || t.RowId > ushort.MaxValue) continue;
                var key = t.Key.ExtractText();
                if (string.IsNullOrWhiteSpace(key)) continue;
                list.Add(((ushort)t.RowId, key));
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Chargement de la feuille ActionTimeline échoué"); }
        _timelines = list;
        return _timelines;
    }

    private const int MaxTimelineResults = 200;
    private ushort DrawTimelinePicker(string id)
    {
        ushort result = 0;
        ImGui.SetNextItemWidth(150 * ImGuiHelpers.GlobalScale);
        using var combo = UiSharedService.Combo(Loc.Get("HousingNpc.Editor.TimelineFind") + "##tlp" + id, string.Empty);
        if (!combo) return 0;

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##tls" + id, Loc.Get("HousingNpc.Editor.Search"), ref _timelineFilter, 50);
        if (string.IsNullOrWhiteSpace(_timelineFilter))
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.TimelineFindHint"));
            return 0;
        }

        int shown = 0;
        foreach (var (tid, key) in Timelines())
        {
            if (!key.Contains(_timelineFilter, StringComparison.OrdinalIgnoreCase)) continue;
            if (++shown > MaxTimelineResults)
            {
                ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.TimelineTooMany"));
                break;
            }
            if (ImGui.Selectable($"{key}  ({tid})##tl{id}_{tid}")) result = tid;
        }
        return result;
    }

    private void DrawEmoteIcon(uint iconId, float size)
    {
        if (iconId != 0 && !_badIcons.Contains(iconId))
        {
            try
            {
                var wrap = _textureProvider.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrDefault();
                if (wrap != null) { ImGui.Image(wrap.Handle, new Vector2(size)); return; }
            }
            catch
            {
                _badIcons.Add(iconId);
            }
        }
        ImGui.Dummy(new Vector2(size));
    }

    private string EmoteName(ushort id)
    {
        if (id == 0) return Loc.Get("HousingNpc.Editor.EmoteNone");
        foreach (var (eid, name, _) in Emotes())
            if (eid == id) return name;
        return $"Emote {id}";
    }

    private ushort DrawEmoteCombo(string id, ushort current, out bool changed, string? label = null)
    {
        changed = false;
        ushort result = current;
        ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
        using var combo = UiSharedService.Combo((label ?? Loc.Get("HousingNpc.Editor.Emote")) + "##" + id, EmoteName(current));
        if (combo)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##es" + id, Loc.Get("HousingNpc.Editor.Search"), ref _emoteFilter, 50);
            var iconSize = ImGui.GetTextLineHeight();
            foreach (var (eid, ename, eicon) in Emotes())
            {
                if (!string.IsNullOrEmpty(_emoteFilter) && !ename.Contains(_emoteFilter, StringComparison.OrdinalIgnoreCase)) continue;
                DrawEmoteIcon(eicon, iconSize);
                ImGui.SameLine();
                // L'identifiant ImGui d'un Selectable dérive de son libellé : deux émotes homonymes
                // partageaient le même, et seule la première répondait au clic. On y ajoute l'id.
                if (ImGui.Selectable(ename + "##" + id + "_" + eid.ToString(CultureInfo.InvariantCulture), eid == current))
                {
                    result = eid;
                    changed = true;
                }
            }
        }
        return result;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct SceneEdit(HousingNpcScenario Scene, bool IsDecor, string? AddBlocked, string? PlacementBlocked);
}
