using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Runtime.InteropServices;
using UmbraSync.API.Dto.CharaData;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Localization;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.UI;
using UmbraSync.UI.Components;
using NpcPoseCatalog = UmbraSync.Modules.Housing.Services.NpcPoseCatalog;

namespace UmbraSync.Modules.Housing.UI;

public sealed partial class HousingNpcSceneEditorUi : WindowMediatorSubscriberBase
{
    private const string WindowId = "HousingNpcSceneEditor";
    private const string SceneMenuId = "##sceneMenu";
    private const string MoreMenuId = "##moreMenu";
    private const string AddMenuId = "##addMenu";
    private const long DecorSaveDelayMs = 500;
    private const long SuccessDurationMs = 6000;
    private const long TitleRefreshMs = 1000;
    private const int MaxNameLength = 64;
    private const float TwoPaneWidth = 600f;
    private const float ListWidth = 230f;
    private const float MinTitleWidth = 190f;
    private const float TitleZoom = 1.18f;

    private readonly HousingNpcScenarioService _service;
    private readonly DecorNpcService _decorNpcs;
    private readonly HousingScenarioManager _scenarioManager;
    private readonly PlaceManager _places;
    private readonly UiSharedService _uiShared;
    private readonly IDataManager _dataManager;
    private readonly ITextureProvider _textureProvider;
    private readonly NpcPoseCatalog _poseCatalog;
    private readonly Dictionary<string, (int Save, int Placement)> _editedScenes = new(StringComparer.Ordinal);
    private string _selectedSceneId = string.Empty;
    private string _drawnSceneId = string.Empty;
    private string _entryId = string.Empty;
    private int _entryIndex;
    private bool _isMarkerHidden;
    private bool _isWide = true;
    private bool _showsDetail;
    private bool _hasUnseenChanges;
    private (string SceneId, string Previous, Task Add)? _pendingAdd;
    private string _renamedSceneId = string.Empty;
    private string _renameText = string.Empty;
    private bool _renameNeedsFocus;
    private HubSuccess? _seenSuccess;
    private long _successUntil;
    private long _titleDueAt;
    private string _decorSourceFile = string.Empty;
    private string _decorUnsavedSceneId = string.Empty;
    private long _decorChangedAt;
    private long _decorEditTimestamp;
    private readonly Dictionary<string, int> _editedDecors = new(StringComparer.Ordinal);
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
        Size = new Vector2(760, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(420, 360),
            MaximumSize = new Vector2(1200, 1400),
        };
        Mediator.Subscribe<OpenDecorNpcEditorMessage>(this, (msg) => OpenDecor(msg.SourceFile, msg.Title));
        Mediator.Subscribe<OpenHousingNpcEditorMessage>(this, (msg) => OpenHousing(msg.SceneId));
    }

    public bool IsDecorMode => _decorSourceFile.Length > 0;

    public HousingNpcScenario? PlaceableDecorScene
        => _decorNpcs.IsEditedSceneHere ? CurrentDecorScene() : null;

    private string? BusyReason => _scenarioManager.IsBusy ? Loc.Get("HousingNpc.Editor.Busy") : null;

    private bool IsMovingAll => string.Equals(_service.SelectedEntryId, HousingNpcScenarioService.WholeSceneSelection, StringComparison.Ordinal);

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
        _seenSuccess = _scenarioManager.LastSuccess;
    }

    public override void OnClose()
    {
        _service.IsEditorOpen = false;
        LeaveDecor();
        SaveScenes();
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
                SaveScenes();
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
        _isWide = ImGui.GetContentRegionAvail().X >= TwoPaneWidth * ImGuiHelpers.GlobalScale;
        if (IsDecorMode) DrawDecorEditor();
        else DrawHousingEditor();
        DrawPickers();
    }

    private void OpenDecor(string sourceFile, string title)
    {
        if (string.IsNullOrWhiteSpace(sourceFile)) return;

        SaveDecorChanges();
        _decorSourceFile = sourceFile;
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
        _service.SelectedEntryId = string.Empty;
        _ = RunSafeAsync(_decorNpcs.EndEditAsync);
        WindowName = $"{Loc.Get("HousingNpc.Editor.Title")}###{WindowId}";
        _titleDueAt = 0;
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

    private void MarkChanged(SceneEdit edit, HousingNpcEntry entry)
    {
        if (!edit.IsDecor)
        {
            int placement = _editedScenes.TryGetValue(edit.Scene.Id, out var known) ? known.Placement : -1;
            _editedScenes[edit.Scene.Id] = (_service.SaveCount, entry.IsOff ? placement : _service.PlacementCount);
            return;
        }

        _decorUnsavedSceneId = edit.Scene.Id;
        _decorChangedAt = Environment.TickCount64;
        _decorEditTimestamp = StageShareManager.EditTimestamp;
        if (!entry.IsOff) _editedDecors[edit.Scene.Id] = _service.PreviewCountOf(edit.Scene.Id);
    }

    private void SaveDecorChanges()
    {
        if (_decorUnsavedSceneId.Length == 0) return;

        string sceneId = _decorUnsavedSceneId;
        long editedAt = _decorEditTimestamp;
        _decorUnsavedSceneId = string.Empty;
        _ = RunSafeAsync(() => Task.Run(() => _service.PersistScene(sceneId, changedAt: editedAt)));
    }

    private void SaveScenes()
    {
        if (_editedScenes.Keys.Any(IsUnsaved)) _ = RunSafeAsync(() => Task.Run(_service.PersistScenes));
    }

    private bool IsUnsaved(string sceneId) => _editedScenes.TryGetValue(sceneId, out var edited) && edited.Save == _service.SaveCount;

    private bool IsUnseen(HousingNpcScenario scene) => _editedScenes.TryGetValue(scene.Id, out var edited) && edited.Placement == _service.PlacementCount;

    private bool IsPreviewStale(string sceneId) => _editedDecors.TryGetValue(sceneId, out int seen) && seen == _service.PreviewCountOf(sceneId);

    private void ShowScenes()
    {
        bool isUnsaved = _editedScenes.Keys.Any(IsUnsaved);
        _editedScenes.Clear();
        _ = RunInBackgroundAsync(isUnsaved ? _service.PersistAndRefreshAsync : _service.RefreshLocalScenesAsync);
    }

    private void ApplyChanges(SceneEdit edit)
    {
        if (!edit.IsDecor)
        {
            ShowScenes();
            return;
        }

        bool changed = _decorUnsavedSceneId.Length > 0;
        _decorUnsavedSceneId = string.Empty;
        _editedDecors.Remove(edit.Scene.Id);
        _ = RunInBackgroundAsync(() => _service.PersistAndRefreshAsync(edit.Scene.Id, changed));
    }

    private void RemoveEntry(SceneEdit edit, string entryId)
    {
        _showsDetail = false;
        if (edit.IsDecor)
        {
            _ = RunInBackgroundAsync(() => _service.RemoveEntryAsync(edit.Scene.Id, entryId));
            return;
        }

        _ = RunSafeAsync(() => _service.RemoveEntryAsync(edit.Scene.Id, entryId));
    }

    private string? DecorAddBlockedReason(HousingNpcScenario scene)
    {
        if (scene.Entries.Count >= StageNpcLimits.MaxPublished)
            return Loc.Get("DecorNpc.Editor.LimitReached", StageNpcLimits.MaxPublished);
        return _decorAdd.IsCompleted ? null : Loc.Get("DecorNpc.Editor.Adding");
    }

    private void AddNpc(SceneEdit edit, Func<Task> add)
    {
        string previous = _service.LastAddedEntryId;
        if (!edit.IsDecor)
        {
            if (GroundBlockedReason(edit.Scene) != null) return;
            _pendingAdd = (edit.Scene.Id, previous, RunSafeAsync(add));
            return;
        }

        var scene = PlaceableDecorScene;
        if (scene == null || !string.Equals(scene.Id, edit.Scene.Id, StringComparison.Ordinal) || DecorAddBlockedReason(scene) != null) return;
        _decorAdd = RunInBackgroundAsync(add);
        _pendingAdd = (edit.Scene.Id, previous, _decorAdd);
    }

    private string? GroundBlockedReason(HousingNpcScenario? scene)
        => scene?.LinkedShareIsDelegated != true && _service.IsOffOwnGround(scene) ? _service.PlacementHintFor(scene) : null;

    private async Task CreateSceneAsync(string title)
    {
        string? sceneId = await _service.CreateSceneAsync(title, id => _selectedSceneId = id).ConfigureAwait(false);
        if (sceneId == null) return;

        await _places.AttachSceneAsync(sceneId).ConfigureAwait(false);
    }

    private async Task ImportArrSceneAsync(string path)
    {
        string? sceneId = await _service.ImportArrScenarioAsync(path, id => _selectedSceneId = id).ConfigureAwait(false);
        if (sceneId == null) return;

        await _places.AttachSceneAsync(sceneId).ConfigureAwait(false);
    }

    private async Task MoveSceneHereAsync(string sceneId)
    {
        await _places.MoveSceneHereAsync(sceneId).ConfigureAwait(false);
        _selectedSceneId = sceneId;
    }

    private static bool IsDelegated(HousingNpcScenario scene) => scene is { LinkedShareIsDelegated: true, LinkedShareId.Length: > 0 };

    private bool IsNameLocked(HousingNpcScenario scene) => scene.LinkedShareIsDelegated && _scenarioManager.SessionOf(scene) != null;

    private bool CanPublishFromHere(HousingNpcScenario scene)
        => PlaceImportPolicy.LinkedShareOf(scene) != null && !_scenarioManager.IsNoLongerPublished(scene);

    private bool HasChangesToPublish(HousingNpcScenario scene) => scene.EditedSincePublish || IsUnsaved(scene.Id);

    private void DrawHousingEditor()
    {
        if (_service.CurrentLocation is not { } location)
        {
            _service.SelectedEntryId = string.Empty;
            UiSharedService.ColorTextWrapped(Loc.Get("HousingNpc.Editor.EnterHousing"), ImGuiColors.DalamudGrey);
            return;
        }

        var scenes = _service.ScenesForCurrentRoom();
        var scene = scenes.Find(s => string.Equals(s.Id, _selectedSceneId, StringComparison.Ordinal)) ?? scenes.FirstOrDefault();
        if (scene != null) _selectedSceneId = scene.Id;
        _hasUnseenChanges = scenes.Exists(IsUnseen);
        FollowScene(scene);
        RefreshTitle(scene, location);

        string? blocked = GroundBlockedReason(scene);
        DrawHousingHeader(scenes, scene, location, blocked);
        DrawHousingNotice(scene, blocked, isOutdoor: location.HouseId == 0);
        if (scene != null) DrawCrowdedNotice(scene);

        if (scene != null)
        {
            DrawBody(new SceneEdit(scene, IsDecor: false, blocked, blocked));
            return;
        }

        _service.SelectedEntryId = string.Empty;
        _uiShared.DrawEmptyState(FontAwesomeIcon.TheaterMasks, Loc.Get("HousingNpc.Editor.NoScene.Title"), Loc.Get("HousingNpc.Editor.NoScene.Hint"),
            topPadding: 24f * ImGuiHelpers.GlobalScale);
        DrawChoices("##sceneChoices", SceneChoices(scenes, location));
    }

    private void DrawDecorEditor()
    {
        var scene = CurrentDecorScene();
        string? blocked = _decorNpcs.IsEditedSceneHere ? null : Loc.Get("DecorNpc.Editor.Elsewhere");
        FollowScene(scene);
        DrawDecorHeader(scene, blocked);

        if (scene == null)
        {
            _service.SelectedEntryId = string.Empty;
            UiSharedService.ColorTextWrapped(
                Loc.Get(_decorBegin.IsCompleted ? "DecorNpc.Editor.Unavailable" : "DecorNpc.Editor.Opening"), ImGuiColors.DalamudGrey);
            return;
        }

        if (blocked != null) DrawNotice(blocked, ImGuiColors.DalamudYellow, FontAwesomeIcon.MapMarkerAlt);
        else if (_uiShared.StagehandRequirement is { } missing) DrawNotice(missing, ImGuiColors.DalamudGrey, FontAwesomeIcon.InfoCircle);
        else DrawNotice(Loc.Get("DecorNpc.Editor.StagehandHint"), UiSharedService.ThemeAccentSoft, FontAwesomeIcon.InfoCircle);
        DrawCrowdedNotice(scene);

        DrawBody(new SceneEdit(scene, IsDecor: true, blocked ?? DecorAddBlockedReason(scene), blocked));

        if (!ImGui.IsAnyItemActive() && Environment.TickCount64 - _decorChangedAt >= DecorSaveDelayMs)
            SaveDecorChanges();
    }

    private static void DrawCrowdedNotice(HousingNpcScenario scene)
    {
        if (scene.ShownEntries.Count() >= StageNpcLimits.CrowdedCount) DrawNotice(CrowdedWarning, ImGuiColors.DalamudYellow);
    }

    private static string CrowdedWarning => Loc.Get("DecorNpc.Crowded", StageNpcLimits.CrowdedCount);

    private void FollowScene(HousingNpcScenario? scene)
    {
        string sceneId = scene?.Id ?? string.Empty;
        if (string.Equals(sceneId, _drawnSceneId, StringComparison.Ordinal)) return;

        _drawnSceneId = sceneId;
        _entryIndex = 0;
        _showsDetail = false;
        _renamedSceneId = string.Empty;
        SelectEntry(string.Empty);
    }

    private void SelectEntry(string entryId)
    {
        _entryId = entryId;
        _openAction = -1;
        _isMarkerHidden = false;
    }

    private void FollowAddedEntry(string sceneId, HousingNpcEntry[] entries)
    {
        if (_pendingAdd is not { } pending || !string.Equals(pending.SceneId, sceneId, StringComparison.Ordinal)) return;

        if (ImGui.IsAnyItemActive() || ImGuizmo.IsUsing()) return;

        bool isOver = pending.Add.IsCompleted;
        string addedId = _service.LastAddedEntryId;
        if (!string.Equals(addedId, pending.Previous, StringComparison.Ordinal) && Array.Find(entries, e => string.Equals(e.Id, addedId, StringComparison.Ordinal)) is { } added)
        {
            SelectEntry(added.Id);
            _showsDetail = true;
            _tab = 0;
            isOver = true;
        }
        if (isOver) _pendingAdd = null;
    }

    private HousingNpcEntry? ResolveEntry(HousingNpcEntry[] entries)
    {
        if (entries.Length == 0) return null;

        int index = Array.FindIndex(entries, e => string.Equals(e.Id, _entryId, StringComparison.Ordinal));
        if (index < 0)
        {
            index = Math.Clamp(_entryIndex, 0, entries.Length - 1);
            SelectEntry(entries[index].Id);
            _showsDetail = false;
        }
        _entryIndex = index;
        return entries[index];
    }

    private void FollowMarker(SceneEdit edit, string entryId)
    {
        if (edit is { IsDecor: true, PlacementBlocked: null } && IsMovingAll) return;
        _service.SelectedEntryId = edit.PlacementBlocked != null || _isMarkerHidden ? string.Empty : entryId;
    }

    private void RefreshTitle(HousingNpcScenario? scene, LocationInfo location)
    {
        long now = Environment.TickCount64;
        if (now < _titleDueAt) return;

        _titleDueAt = now + TitleRefreshMs;
        string? place = scene?.PlaceId is { } placeId ? _places.Find(placeId)?.Name : null;
        if (string.IsNullOrWhiteSpace(place)) place = PlaceKey.From(location) is { } key ? _places.DescribeKey(key) : null;
        string title = Loc.Get("HousingNpc.Editor.Title");
        WindowName = $"{(string.IsNullOrWhiteSpace(place) ? title : title + " · " + place)}###{WindowId}";
    }

    private void DrawHousingHeader(List<HousingNpcScenario> scenes, HousingNpcScenario? scene, LocationInfo location, string? blocked)
    {
        DrawHeader(scene?.Title ?? Loc.Get("HousingNpc.Editor.NoScene.Title"), scene == null ? default : StatusOf(scene), scene,
            opensScenes: true, scene == null ? [] : HousingButtons(scene, PublishBlockedReason(scene, blocked)));
        DrawMenu(SceneMenuId, () => SceneChoices(scenes, location));
        DrawMenu(MoreMenuId, () => HousingActions(scenes, scene, blocked));
    }

    private void DrawDecorHeader(HousingNpcScenario? scene, string? blocked)
    {
        string title = string.IsNullOrWhiteSpace(_decorNpcs.EditedTitle) ? Loc.Get("DecorNpc.Editor.Title") : _decorNpcs.EditedTitle;
        var status = scene == null
            ? default
            : new Status(Loc.Get("DecorNpc.Editor.Status", scene.Entries.Count, StageNpcLimits.MaxPublished), ImGuiColors.DalamudGrey,
                Loc.Get("DecorNpc.Editor.LimitReached", StageNpcLimits.MaxPublished) + "\n" + CrowdedWarning + "\n" + Loc.Get("DecorNpc.Editor.StagehandHint"));

        List<HeaderButton> buttons = [];
        if (scene != null)
        {
            bool isMoving = IsMovingAll;
            buttons.Add(new HeaderButton(Loc.Get(isMoving ? "DecorNpc.Editor.MoveAll.Done" : "DecorNpc.Editor.MoveAll"),
                isMoving ? FontAwesomeIcon.Check : FontAwesomeIcon.ArrowsAlt,
                () => _service.SelectedEntryId = isMoving ? string.Empty : HousingNpcScenarioService.WholeSceneSelection,
                Loc.Get("DecorNpc.Editor.MoveAll.Tooltip"),
                blocked ?? (scene.Entries.Count == 0 ? Loc.Get("DecorNpc.Editor.MoveAll.Empty") : null)));
        }
        buttons.Add(new HeaderButton(Loc.Get("DecorNpc.Editor.BackToHousing"), FontAwesomeIcon.Home, LeaveDecor, Loc.Get("DecorNpc.Editor.BackToHousing.Tooltip"), null));

        DrawHeader(title, status, null, opensScenes: false, buttons);
        DrawMenu(MoreMenuId, () => DecorActions(scene, blocked));
    }

    private void DrawHeader(string title, Status status, HousingNpcScenario? switched, bool opensScenes, List<HeaderButton> buttons)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float gap = 8f * scale;
        float width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorScreenPos();
        float moreWidth = CapsuleButton.MeasureWidth("##more", FontAwesomeIcon.EllipsisH);
        float buttonsWidth = buttons.Sum(b => CapsuleButton.MeasureWidth(b.Label, b.Icon) + gap);
        float left = switched == null ? 0f : ToggleSwitch.MeasureWidth("##shown") + gap;
        bool isStacked = buttons.Count > 0 && width - left - moreWidth - gap - buttonsWidth < MinTitleWidth * scale;
        float titleWidth = width - left - moreWidth - gap - (isStacked ? 0f : buttonsWidth);

        float titleHeight;
        using (UiSharedService.PushListZoom(TitleZoom)) titleHeight = ImGui.GetFrameHeight();
        float textHeight = titleHeight + (status.Text == null ? 0f : ImGui.GetTextLineHeight());
        float height = MathF.Max(CapsuleButton.HitRegionHeight, textHeight);
        float controlY = start.Y + (height - CapsuleButton.HitRegionHeight) / 2f;

        if (switched != null)
        {
            ImGui.SetCursorScreenPos(start with { Y = start.Y + (height - ImGui.GetFrameHeight()) / 2f });
            bool isEnabled = switched.Enabled;
            if (ToggleSwitch.Draw("##shown", ref isEnabled))
            {
                switched.Enabled = isEnabled;
                _editedScenes.Clear();
                _ = RunInBackgroundAsync(_service.PersistAndRefreshAsync);
            }
            UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.SceneToggleTip"));
        }

        var titleStart = new Vector2(start.X + left, MathF.Round(start.Y + (height - textHeight) / 2f));
        ImGui.SetCursorScreenPos(titleStart);
        if (switched != null && IsRenaming(switched)) DrawRenameField(switched, titleWidth);
        else DrawTitle(title, titleWidth, titleHeight, opensScenes);

        if (status.Text != null)
        {
            ImGui.SetCursorScreenPos(titleStart + new Vector2(0f, titleHeight));
            string shown = UiSharedService.TruncateToWidth(status.Text, titleWidth);
            UiSharedService.ColorText(shown, status.Color);
            string? tooltip = string.Equals(shown, status.Text, StringComparison.Ordinal) ? status.Tooltip : status.Text + (status.Tooltip == null ? string.Empty : "\n" + status.Tooltip);
            if (tooltip != null) UiSharedService.AttachToolTip(tooltip);
        }

        if (!isStacked && buttons.Count > 0)
        {
            ImGui.SetCursorScreenPos(new Vector2(start.X + width - moreWidth - buttonsWidth, controlY));
            foreach (var button in buttons)
            {
                DrawHeaderButton(button);
                ImGui.SameLine(0f, gap);
            }
        }

        ImGui.SetCursorScreenPos(new Vector2(start.X + width - moreWidth, controlY));
        if (CapsuleButton.Draw("##more", FontAwesomeIcon.EllipsisH)) ImGui.OpenPopup(MoreMenuId);
        UiSharedService.AttachToolTip(Loc.Get("Places.Ui.More"));

        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(width, height));
        if (!isStacked) return;

        for (int i = 0; i < buttons.Count; i++)
        {
            if (i > 0) CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(buttons[i].Label, buttons[i].Icon));
            DrawHeaderButton(buttons[i]);
        }
    }

    private static void DrawHeaderButton(HeaderButton button)
    {
        using (ImRaii.Disabled(button.Blocked != null))
        {
            if (CapsuleButton.Draw(button.Label, button.Icon) && button.Blocked == null) button.Run();
        }
        UiSharedService.AttachToolTip(button.Blocked ?? button.Tooltip);
    }

    private void DrawTitle(string title, float maxWidth, float height, bool opensScenes)
    {
        float scale = ImGuiHelpers.GlobalScale;
        var chevron = opensScenes ? UiSharedService.GetIconSize(FontAwesomeIcon.ChevronDown) : Vector2.Zero;
        float chevronSpace = opensScenes ? chevron.X + 8f * scale : 0f;
        var start = ImGui.GetCursorScreenPos();

        using var zoom = UiSharedService.PushListZoom(TitleZoom);
        string shown = UiSharedService.TruncateToWidth(title, maxWidth - chevronSpace);
        var size = ImGui.CalcTextSize(shown);
        var area = new Vector2(MathF.Max(1f, size.X + chevronSpace), height);
        bool isHovered = false;
        if (opensScenes)
        {
            if (ImGui.InvisibleButton("##title", area)) ImGui.OpenPopup(SceneMenuId);
            isHovered = ImGui.IsItemHovered();
            UiSharedService.ShowHandOnHover();
        }
        else
        {
            ImGui.Dummy(area);
        }
        if (!string.Equals(shown, title, StringComparison.Ordinal)) UiSharedService.AttachToolTip(title);
        else if (opensScenes) UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.Scenes.Tooltip"));

        ImGui.GetWindowDrawList().AddText(new Vector2(start.X, MathF.Round(start.Y + (height - size.Y) / 2f)),
            ImGui.GetColorU32(isHovered ? UiSharedService.ThemeNavTextHovered : UiSharedService.ThemeNavTextActive), shown);
        if (opensScenes)
            IconTile.DrawGlyph(_uiShared.IconFont, FontAwesomeIcon.ChevronDown, new Vector2(start.X + size.X + 8f * scale, start.Y + (height - chevron.Y) / 2f), UiSharedService.ThemeAccentSoft);
    }

    private void BeginRename(HousingNpcScenario scene)
    {
        _renamedSceneId = scene.Id;
        _renameText = scene.Title;
        _renameNeedsFocus = true;
    }

    private bool IsRenaming(HousingNpcScenario scene)
        => string.Equals(_renamedSceneId, scene.Id, StringComparison.Ordinal) && !IsNameLocked(scene);

    private void DrawRenameField(HousingNpcScenario scene, float width)
    {
        using (UiSharedService.PushListZoom(TitleZoom))
        {
            if (_renameNeedsFocus) ImGui.SetKeyboardFocusHere();
            _renameNeedsFocus = false;
            ImGui.SetNextItemWidth(width);
            ImGui.InputTextWithHint("##rename", Loc.Get("HousingNpc.Editor.SceneName"), ref _renameText, MaxNameLength);
        }
        if (!ImGui.IsItemDeactivated()) return;

        _renamedSceneId = string.Empty;
        string title = _renameText.Trim();
        if (title.Length == 0 || string.Equals(title, scene.Title, StringComparison.Ordinal)) return;
        scene.Title = title;
        _ = RunSafeAsync(() => Task.Run(_service.PersistScenes));
    }

    private Status StatusOf(HousingNpcScenario scene)
    {
        if (_scenarioManager.SessionOf(scene) is { } session)
        {
            var (state, needsAttention) = session.Describe();
            List<string> others = [.. session.Participants.Where(p => !string.Equals(p.UID, _scenarioManager.OwnUid, StringComparison.Ordinal)).Select(p => p.AliasOrUID)];
            string company = others.Count == 0 ? Loc.Get("Places.Ui.Session.Alone") : Loc.Get("Places.Ui.Session.With", string.Join(", ", others));
            if (needsAttention) return new Status(state, ImGuiColors.DalamudYellow, company);

            string sent = session.IsWaiting || (session.SentAt ?? session.SyncedAt) is not { } at
                ? Loc.Get("Places.Ui.Session.Syncing")
                : Loc.Get(session.SentAt == null ? "HousingNpc.Editor.Status.CurrentAt" : "HousingNpc.Editor.Status.SentAt", at.ToString("t", Loc.CurrentCulture));
            if (others.Count == 0) return new Status(sent, ImGuiColors.DalamudGrey, company);
            return new Status(sent + " · " + Loc.Get(others.Count == 1 ? "HousingNpc.Editor.Status.WithOne" : "HousingNpc.Editor.Status.WithMany", string.Join(", ", others)),
                UiSharedService.ThemeSuccess, null);
        }

        if (_scenarioManager.ProgressStatus is { } progress) return new Status(progress, ImGuiColors.DalamudGrey, null);
        if (PlaceImportPolicy.LinkedShareOf(scene) == null)
            return new Status(Loc.Get("HousingNpc.Editor.Status.NotPublished"), ImGuiColors.DalamudGrey, Loc.Get("HousingNpc.Editor.Status.NotPublished.Tooltip"));
        if (_scenarioManager.IsNoLongerPublished(scene))
            return new Status(Loc.Get("HousingNpc.Editor.Status.NoLongerPublished"), ImGuiColors.DalamudGrey, Loc.Get("HousingScenario.Error.NoLongerPublished"));

        string state2 = "HousingNpc.Editor.Status.UpToDate";
        if (_scenarioManager.IsOnlineNewer(scene)) state2 = "HousingNpc.Editor.Status.Outdated";
        else if (HasChangesToPublish(scene)) state2 = "HousingNpc.Editor.Status.Edited";
        return new Status(Loc.Get(IsDelegated(scene) ? state2 + ".Delegated" : state2), ImGuiColors.DalamudGrey,
            IsDelegated(scene) ? Loc.Get("HousingNpc.Editor.DelegatedBadgeTip") : null);
    }

    private static string? PublishBlockedReason(HousingNpcScenario scene, string? blocked) => PlaceImportPolicy.LinkedShareOf(scene) == null ? blocked : null;

    private List<HeaderButton> HousingButtons(HousingNpcScenario scene, string? blocked)
    {
        if (_scenarioManager.SessionOf(scene) != null)
        {
            return
            [
                new HeaderButton(Loc.Get("Places.Ui.Session.Leave"), FontAwesomeIcon.SignOutAlt, () => _ = RunSafeAsync(_scenarioManager.LeaveSessionAsync),
                    Loc.Get("Places.Ui.Session.Npc.Leave.Tooltip"), BusyReason),
            ];
        }
        if (!CanPublishFromHere(scene) || _scenarioManager.IsOnlineNewer(scene)) return [];
        if (HasChangesToPublish(scene)) return [PublishButton(scene, blocked)];
        return JoinButton(scene) is { } join ? [join] : [];
    }

    private HeaderButton PublishButton(HousingNpcScenario scene, string? blocked)
        => new(Loc.Get(scene.LinkedShareIsDelegated ? "HousingNpc.Editor.DelegatedRepublish" : "HousingNpc.Editor.OwnRepublish"), FontAwesomeIcon.PaperPlane,
            () => Publish(() => _scenarioManager.RepublishEditedSceneAsync(scene)),
            Loc.Get(scene.LinkedShareIsDelegated ? "HousingNpc.Editor.DelegatedRepublishTip" : "HousingNpc.Editor.OwnRepublishTip"), blocked ?? BusyReason);

    private HeaderButton? JoinButton(HousingNpcScenario scene)
    {
        if (PlaceImportPolicy.LinkedShareOf(scene) is not { } shareId || !_scenarioManager.CanEditTogether(shareId)) return null;
        return new HeaderButton(Loc.Get("Places.Ui.Session.Join"), FontAwesomeIcon.Users, () => _ = RunSafeAsync(() => _scenarioManager.JoinSessionAsync(shareId)),
            Loc.Get(_scenarioManager.Session == null ? "Places.Ui.Session.Npc.Join.Tooltip" : "Places.Ui.Session.Npc.Join.Switch"), BusyReason);
    }

    private void Publish(Func<Task> publish)
        => _ = RunInBackgroundAsync(() =>
        {
            _service.PersistScenes();
            return publish();
        });

    private void RetrieveOnline(HousingNpcScenario scene)
    {
        if (PlaceImportPolicy.LinkedShareOf(scene) is not { } shareId) return;
        Publish(() => scene.LinkedShareIsDelegated ? _scenarioManager.ImportSharedSceneForEditingAsync(shareId) : _scenarioManager.RetrieveOwnSceneAsync(scene.Id));
    }

    private static string RetrieveTip(HousingNpcScenario scene)
        => Loc.Get(scene.LinkedShareIsDelegated ? "HousingNpc.Editor.RetrieveVersionTip" : "HousingNpc.Editor.RetrieveOwnVersionTip");

    private static void DrawNotice(string text, Vector4 color, FontAwesomeIcon icon = FontAwesomeIcon.ExclamationTriangle, Action? drawActions = null)
    {
        UiSharedService.DrawNotice(text, color, icon, drawActions);
        ImGuiHelpers.ScaledDummy(4f);
    }

    private void DrawHousingNotice(HousingNpcScenario? scene, string? blocked, bool isOutdoor)
    {
        var session = scene == null ? null : _scenarioManager.SessionOf(scene);
        if (session is { IsSyncing: false } && (session.PendingProblem ?? session.Error) is { } problem)
        {
            DrawNotice(problem, ImGuiColors.DalamudYellow, drawActions: session.PendingProblem == null ? null : () =>
            {
                if (CapsuleButton.DrawInline(Loc.Get("Places.Ui.Ground.PublishAnyway"), FontAwesomeIcon.PaperPlane)) _scenarioManager.ConfirmSession();
            });
            return;
        }
        if (session == null && _scenarioManager.LastError is { Length: > 0 } error)
        {
            DrawErrorNotice(scene, error, blocked);
            return;
        }
        if (RecentSuccess() is { } success)
        {
            DrawNotice(success.Detail.Length == 0 ? success.Message : success.Message + "\n" + success.Detail, UiSharedService.ThemeSuccess, FontAwesomeIcon.Check);
            return;
        }

        if (scene?.HiddenByPlace == true)
            DrawNotice(Loc.Get(isOutdoor ? "Places.Ui.Npc.HiddenInEditor.Outdoor" : "Places.Ui.Npc.HiddenInEditor"), ImGuiColors.DalamudYellow, FontAwesomeIcon.EyeSlash);
        else if (blocked != null)
            DrawNotice(scene != null && string.Equals(blocked, HousingGroundService.PlacementHint, StringComparison.Ordinal) ? Loc.Get("HousingNpc.Editor.TooFar") : blocked, ImGuiColors.DalamudYellow, FontAwesomeIcon.MapMarkerAlt);
        else if (scene != null && session == null && CanPublishFromHere(scene) && _scenarioManager.IsOnlineNewer(scene))
            DrawNotice(Loc.Get("Places.Ui.CoEdit.Copy.Outdated"), ImGuiColors.DalamudYellow, drawActions: () => DrawVersionButtons(scene, PublishBlockedReason(scene, blocked), HasChangesToPublish(scene)));
        else if (scene is { LinkedShareIsDelegated: false } && _service.ToleratedNotice() is { } tolerated)
            DrawNotice(tolerated, ImGuiColors.DalamudOrange, FontAwesomeIcon.MapMarkerAlt);
        else if (session != null)
            DrawNotice(Loc.Get("Places.Ui.Session.Npc.Automatic"), UiSharedService.ThemeAccentSoft, FontAwesomeIcon.InfoCircle);
    }

    private void DrawErrorNotice(HousingNpcScenario? scene, string error, string? blocked)
    {
        var publishAnyway = scene != null && _scenarioManager.CanPublishAnyway(scene.Id) ? _scenarioManager.PublishAnyway : null;
        bool isConflict = scene != null && _scenarioManager.ConflictShareId is { } conflict && PlaceImportPolicy.LinkedShareOf(scene) == conflict;
        string anyway = Loc.Get("Places.Ui.Ground.PublishAnyway");
        string dismiss = Loc.Get("HousingNpc.Editor.Dismiss");
        DrawNotice(error, publishAnyway == null ? ImGuiColors.DalamudRed : ImGuiColors.DalamudOrange, drawActions: () =>
        {
            if (isConflict)
            {
                DrawVersionButtons(scene!, PublishBlockedReason(scene!, blocked), canPublishMine: true);
                ContinueNoticeRow(publishAnyway == null ? dismiss : anyway, publishAnyway == null ? FontAwesomeIcon.Times : FontAwesomeIcon.PaperPlane);
            }
            if (publishAnyway != null)
            {
                using (ImRaii.Disabled(_scenarioManager.IsBusy))
                {
                    if (CapsuleButton.DrawInline(anyway, FontAwesomeIcon.PaperPlane) && !_scenarioManager.IsBusy) Publish(publishAnyway);
                }
                ContinueNoticeRow(dismiss, FontAwesomeIcon.Times);
            }
            if (CapsuleButton.DrawInline(dismiss, FontAwesomeIcon.Times)) _scenarioManager.ClearError();
        });
    }

    private void DrawVersionButtons(HousingNpcScenario scene, string? blocked, bool canPublishMine)
    {
        using (ImRaii.Disabled(_scenarioManager.IsBusy))
        {
            if (CapsuleButton.DrawInline(Loc.Get("Places.Ui.CoEdit.RetrieveVersion"), FontAwesomeIcon.Download) && UiSharedService.CtrlPressed() && !_scenarioManager.IsBusy)
                RetrieveOnline(scene);
        }
        UiSharedService.AttachToolTip(RetrieveTip(scene));
        if (!canPublishMine) return;

        string label = Loc.Get("HousingNpc.Editor.PublishMine");
        ContinueNoticeRow(label, FontAwesomeIcon.PaperPlane);
        bool canPublish = !_scenarioManager.IsBusy && blocked == null;
        using (ImRaii.Disabled(!canPublish))
        {
            if (CapsuleButton.DrawInline(label, FontAwesomeIcon.PaperPlane, CapsuleButtonRole.Warning) && UiSharedService.CtrlPressed() && canPublish)
                Publish(() => _scenarioManager.RepublishEditedSceneAsync(scene, overwriteRemote: true));
        }
        UiSharedService.AttachToolTip(blocked ?? Loc.Get("HousingNpc.Editor.ForceRepublishTip"));
    }

    private static void ContinueNoticeRow(string nextLabel, FontAwesomeIcon nextIcon)
        => CapsuleButton.ContinueRow(CapsuleButton.MeasureWidth(nextLabel, nextIcon) + 8f * ImGuiHelpers.GlobalScale);

    private HubSuccess? RecentSuccess()
    {
        var success = _scenarioManager.LastSuccess;
        if (!ReferenceEquals(success, _seenSuccess))
        {
            _seenSuccess = success;
            _successUntil = Environment.TickCount64 + SuccessDurationMs;
        }
        return Environment.TickCount64 < _successUntil ? success : null;
    }

    private void DrawBody(SceneEdit edit)
    {
        HousingNpcEntry[] entries = [.. edit.Scene.Entries];
        FollowAddedEntry(edit.Scene.Id, entries);
        if (ResolveEntry(entries) is not { } entry)
        {
            _service.SelectedEntryId = string.Empty;
            _uiShared.DrawEmptyState(FontAwesomeIcon.UserPlus, Loc.Get("HousingNpc.Editor.FirstNpc.Title"), Loc.Get("HousingNpc.Editor.FirstNpc.Hint"),
                topPadding: 24f * ImGuiHelpers.GlobalScale);
            DrawChoices("##firstNpc", AppearanceChoices(edit));
            return;
        }

        float scale = ImGuiHelpers.GlobalScale;
        bool showsList = _isWide || !_showsDetail;
        bool showsDetail = _isWide || _showsDetail;
        bool showsBar = edit.IsDecor ? IsPreviewStale(edit.Scene.Id) && edit.PlacementBlocked == null : _hasUnseenChanges;
        float barHeight = CapsuleButton.HitRegionHeight;
        var start = ImGui.GetCursorScreenPos();
        float height = MathF.Max(80f * scale, ImGui.GetContentRegionAvail().Y - (showsBar ? barHeight + ImGui.GetStyle().ItemSpacing.Y : 0f));
        FollowMarker(edit, showsDetail ? entry.Id : string.Empty);

        var drawList = ImGui.GetWindowDrawList();
        uint line = ImGui.GetColorU32(UiSharedService.ThemeSeparator);
        drawList.AddLine(start, start with { X = start.X + ImGui.GetContentRegionAvail().X }, line, scale);

        if (showsList)
        {
            using (var list = ImRaii.Child("##npcs", new Vector2(_isWide ? ListWidth * scale : 0f, height), false))
            {
                if (list) DrawNpcList(edit, entries, showsDetail);
            }
        }
        if (showsList && showsDetail)
        {
            ImGui.SameLine(0f, 0f);
            var divider = ImGui.GetCursorScreenPos() + new Vector2(4f * scale, 0f);
            drawList.AddLine(divider, divider with { Y = divider.Y + height }, line, scale);
            ImGui.SetCursorScreenPos(divider + new Vector2(8f * scale, 0f));
        }
        if (showsDetail)
        {
            using var detail = ImRaii.Child("##npc" + entry.Id, new Vector2(0f, height), false);
            if (detail) DrawInspector(edit, entry);
        }
        if (showsBar) DrawApplyBar(edit, barHeight);
    }

    private void DrawNpcList(SceneEdit edit, HousingNpcEntry[] entries, bool showsSelection)
    {
        float footer = CapsuleButton.HitRegionHeight + ImGui.GetStyle().ItemSpacing.Y;
        using (var rows = ImRaii.Child("##rows", new Vector2(0f, -footer), false))
        {
            if (rows)
            {
                ImGuiHelpers.ScaledDummy(2f);
                foreach (var entry in entries)
                    DrawNpcRow(edit, entry, showsSelection && string.Equals(entry.Id, _entryId, StringComparison.Ordinal));
            }
        }

        using (ImRaii.Disabled(edit.AddBlocked != null))
        {
            string label = CapsuleButton.Truncate(Loc.Get("HousingNpc.Editor.AddNpc"), FontAwesomeIcon.Plus, ImGui.GetContentRegionAvail().X);
            if (CapsuleButton.Draw(label + "##addNpc", FontAwesomeIcon.Plus) && edit.AddBlocked == null) ImGui.OpenPopup(AddMenuId);
        }
        if (edit.AddBlocked != null) UiSharedService.AttachToolTip(edit.AddBlocked);
        DrawMenu(AddMenuId, () => [Caption(Loc.Get("HousingNpc.Editor.AddNpc.Where")), .. AppearanceChoices(edit)]);
    }

    private void DrawNpcRow(SceneEdit edit, HousingNpcEntry entry, bool isSelected)
    {
        using var id = ImRaii.PushId(entry.Id);
        float scale = ImGuiHelpers.GlobalScale;
        float lineHeight = ImGui.GetTextLineHeight();
        float padding = 6f * scale;
        var min = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, MathF.Round(lineHeight * 2f + padding * 2f + 2f * scale));
        bool isHovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(min, min + size);
        var drawList = ImGui.GetWindowDrawList();
        if (isSelected || isHovered)
        {
            drawList.AddRectFilled(min, min + size, ImGui.GetColorU32(isSelected ? UiSharedService.ThemeButtonActive : UiSharedService.ThemeFrameBgHovered),
                UiSharedService.RadiusCard * scale);
        }

        ImGui.SetCursorScreenPos(min + new Vector2(padding, (size.Y - ImGui.GetFrameHeight()) / 2f));
        bool isOn = !entry.IsOff;
        if (ToggleSwitch.Draw("##on", ref isOn)) ShowEntry(edit, entry.Id, isOn);
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.NpcToggleTip"));

        float textLeft = padding + ToggleSwitch.MeasureWidth("##on") + 8f * scale;
        ImGui.SetCursorScreenPos(min + new Vector2(textLeft, 0f));
        bool isClicked = ImGui.InvisibleButton("##row", new Vector2(MathF.Max(1f, size.X - textLeft), size.Y));
        UiSharedService.ShowHandOnHover();

        bool hasMarker = isSelected && !_isMarkerHidden && edit.PlacementBlocked == null && !IsMovingAll;
        var iconSize = UiSharedService.GetIconSize(FontAwesomeIcon.LocationCrosshairs);
        if (hasMarker)
        {
            IconTile.DrawGlyph(_uiShared.IconFont, FontAwesomeIcon.LocationCrosshairs, min + new Vector2(size.X - padding - iconSize.X, (size.Y - iconSize.Y) / 2f),
                UiSharedService.ThemeAccentSoft);
        }

        var text = min + new Vector2(textLeft, padding);
        float textWidth = MathF.Max(20f * scale, size.X - textLeft - padding - (isSelected ? iconSize.X + padding : 0f));
        bool isUnnamed = string.IsNullOrWhiteSpace(entry.DisplayName);
        string name = isUnnamed ? Loc.Get("HousingScenario.Session.Unnamed") : entry.DisplayName;
        string shownName = UiSharedService.TruncateToWidth(name, textWidth);
        string detail = entry.IsOff ? Loc.Get("HousingNpc.Editor.Row.Off") : DescribeEntry(entry);
        string shownDetail = UiSharedService.TruncateToWidth(detail, textWidth);
        drawList.AddText(text, ImGui.GetColorU32(isUnnamed || entry.IsOff ? ImGuiColors.DalamudGrey : UiSharedService.ThemeNavTextActive), shownName);
        drawList.AddText(text + new Vector2(0f, lineHeight + 2f * scale), ImGui.GetColorU32(isSelected ? UiSharedService.ThemeNavTextHovered : ImGuiColors.DalamudGrey), shownDetail);

        List<string> tooltip = [];
        if (!string.Equals(shownName, name, StringComparison.Ordinal) || !string.Equals(shownDetail, detail, StringComparison.Ordinal)) tooltip.Add(name + "\n" + detail);
        if (_isWide && isSelected && edit.PlacementBlocked == null) tooltip.Add(Loc.Get(hasMarker ? "HousingNpc.Editor.Marker.Hide" : "HousingNpc.Editor.Marker.Show"));
        if (tooltip.Count > 0) UiSharedService.AttachToolTip(string.Join("\n", tooltip));

        if (!isClicked) return;
        if (isSelected && !IsMovingAll) _isMarkerHidden = !_isMarkerHidden;
        else SelectEntry(entry.Id);
        if (IsMovingAll) _service.SelectedEntryId = string.Empty;
        _showsDetail = true;
    }

    private void ShowEntry(SceneEdit edit, string entryId, bool isShown)
    {
        if (string.Equals(_decorUnsavedSceneId, edit.Scene.Id, StringComparison.Ordinal)) SaveDecorChanges();
        _ = RunInBackgroundAsync(() => _service.SetEntryShownAsync(edit.Scene.Id, entryId, isShown));
    }

    private string DescribeEntry(HousingNpcEntry entry)
    {
        int count = entry.Actions.Count;
        string pose = DescribePose(entry);
        if (count == 0) return pose;
        return count == 1 ? Loc.Get("HousingNpc.Editor.Row.OneAction", pose) : Loc.Get("HousingNpc.Editor.Row.Actions", pose, count);
    }

    private void DrawApplyBar(SceneEdit edit, float height)
    {
        float scale = ImGuiHelpers.GlobalScale;
        var start = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        string label = Loc.Get("HousingNpc.Editor.Apply");
        float buttonWidth = CapsuleButton.MeasureWidth(label, FontAwesomeIcon.Check);
        float inset = 8f * scale;

        var drawList = ImGui.GetWindowDrawList();
        var max = start + new Vector2(width, height);
        drawList.AddRectFilled(start, max, ImGui.GetColorU32(UiSharedService.ThemePopupBg), height / 2f);
        drawList.AddRect(start, max, ImGui.GetColorU32(UiSharedService.ThemeBorder), height / 2f, ImDrawFlags.None, scale);
        drawList.AddText(new Vector2(start.X + inset * 2f, MathF.Round(start.Y + (height - ImGui.GetTextLineHeight()) / 2f)), ImGui.GetColorU32(ImGuiCol.Text),
            UiSharedService.TruncateToWidth(Loc.Get("HousingNpc.Editor.Unsaved"), width - buttonWidth - inset * 4f));

        ImGui.SetCursorScreenPos(new Vector2(max.X - buttonWidth - inset, start.Y));
        if (CapsuleButton.Draw(label, FontAwesomeIcon.Check)) ApplyChanges(edit);
        UiSharedService.AttachToolTip(Loc.Get("HousingNpc.Editor.ApplyTip"));
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct SceneEdit(HousingNpcScenario Scene, bool IsDecor, string? AddBlocked, string? PlacementBlocked);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Status(string? Text, Vector4 Color, string? Tooltip);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct HeaderButton(string Label, FontAwesomeIcon Icon, Action Run, string Tooltip, string? Blocked);
}
