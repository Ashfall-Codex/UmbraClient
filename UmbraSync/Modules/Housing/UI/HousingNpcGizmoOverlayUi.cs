using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using System.Numerics;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace UmbraSync.Modules.Housing.UI;

public sealed class HousingNpcGizmoOverlayUi : WindowMediatorSubscriberBase
{
    private const float MinimumYaw = 0.00001f;

    private readonly HousingNpcScenarioService _service;
    private readonly HousingNpcSceneEditorUi _editor;
    private readonly IGameGui _gameGui;

    private Matrix4x4 _gizmoMatrix = Matrix4x4.Identity;
    private Vector3 _gizmoScale = Vector3.One;
    private bool _wasManipulating;
    private bool _manipulationChanged;
    private string _manipulatedEntryId = string.Empty;
    private bool _manipulatedWholeScene;
    private string _manipulatedDecorSceneId = string.Empty;
    private float _groupYaw;

    public HousingNpcGizmoOverlayUi(ILogger<HousingNpcGizmoOverlayUi> logger, MareMediator mediator,
        HousingNpcScenarioService service, HousingNpcSceneEditorUi editor, IGameGui gameGui,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "###HousingNpcGizmoOverlay", performanceCollectorService)
    {
        _service = service;
        _editor = editor;
        _gameGui = gameGui;

        IsOpen = true;
        Flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoNav;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
    }

    public override void PreDraw()
    {
        base.PreDraw();
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos);
        ImGui.SetNextWindowSize(ImGui.GetMainViewport().Size);
    }

    protected override void DrawInternal()
    {
        bool drawn = _editor.IsOpen && (_editor.IsDecorMode ? DrawDecorScene() : DrawHousingScenes());
        TrackManipulation(drawn && ImGuizmo.IsUsing());
    }

    private bool DrawHousingScenes()
    {
        if (_service.CurrentLocation == null) return false;

        var scenes = _service.ScenesForCurrentRoom();
        if (scenes.Count == 0) return false;

        foreach (var scene in scenes)
            DrawScene(scene, wholeScene: false);
        return true;
    }

    private bool DrawDecorScene()
    {
        if (_editor.PlaceableDecorScene is not { } scene) return false;

        bool wholeScene = string.Equals(_service.SelectedEntryId, HousingNpcScenarioService.WholeSceneSelection, StringComparison.Ordinal);
        DrawScene(scene, wholeScene);
        if (wholeScene && scene.Entries.Count > 0) DrawWholeSceneGizmo(scene);
        return true;
    }

    private void DrawScene(HousingNpcScenario scene, bool wholeScene)
    {
        foreach (var entry in scene.Entries)
        {
            var world = new Vector3(entry.X, entry.Y, entry.Z);
            if (!_gameGui.WorldToScreen(world, out var screen)) continue;

            bool isSelected = string.Equals(entry.Id, _service.SelectedEntryId, StringComparison.Ordinal);
            DrawMarker(screen, entry.DisplayName, isSelected || wholeScene);
            if (!isSelected) continue;

            var position = world;
            float rotation = entry.Rotation;
            if (DrawGizmo("##npcGizmo" + entry.Id, ref position, ref rotation,
                    ImGuizmoOperation.Translate | ImGuizmoOperation.RotateY))
            {
                _manipulationChanged = true;
                _service.SetEntryTransformLive(scene.Id, entry.Id, position, rotation);
            }
        }
    }

    private void DrawWholeSceneGizmo(HousingNpcScenario scene)
    {
        var center = StageNpcTransform.Center(scene.Entries);
        if (!_gameGui.WorldToScreen(center, out _)) return;

        var position = center;
        float rotation = _groupYaw;
        if (!DrawGizmo("##npcGizmoAll" + scene.Id, ref position, ref rotation,
                ImGuizmoOperation.Translate | ImGuizmoOperation.RotateY)) return;

        float yaw = StageNpcTransform.WrapAngle(rotation - _groupYaw);
        if (MathF.Abs(yaw) < MinimumYaw) yaw = 0f;
        else _groupYaw = rotation;

        _manipulationChanged = true;
        _service.MoveSceneLive(scene.Id, position - center, yaw);
    }

    private static void DrawMarker(Vector2 screen, string name, bool highlighted)
    {
        float scale = ImGuiHelpers.GlobalScale;
        var drawing = ImGui.GetWindowDrawList();
        uint ring = ImGui.GetColorU32(highlighted ? ImGuiColors.DalamudYellow : UiSharedService.ThemeWindowBg);

        drawing.AddCircle(screen, 8f * scale, ring, 16, (highlighted ? 3f : 2f) * scale);
        drawing.AddCircleFilled(screen, 5f * scale, ImGui.GetColorU32(UiSharedService.WithAlpha(ImGuiColors.DalamudWhite, 0.85f)));
        if (!string.IsNullOrWhiteSpace(name))
            drawing.AddText(screen + new Vector2(12f, -6f) * scale, ring, name);
    }

    private void TrackManipulation(bool manipulating)
    {
        if (manipulating)
        {
            _manipulatedDecorSceneId = _editor.PlaceableDecorScene?.Id ?? string.Empty;
            _manipulatedEntryId = _service.SelectedEntryId;
            _manipulatedWholeScene = string.Equals(_service.SelectedEntryId, HousingNpcScenarioService.WholeSceneSelection, StringComparison.Ordinal);
        }
        else
        {
            if (_wasManipulating) CommitManipulation(_manipulatedDecorSceneId, _manipulatedEntryId, _manipulatedWholeScene, _manipulationChanged);
            _manipulationChanged = false;
            _groupYaw = 0f;
        }
        _wasManipulating = manipulating;
    }

    private void CommitManipulation(string decorSceneId, string entryId, bool wholeScene, bool changed)
    {
        if (!changed) return;
        if (decorSceneId.Length == 0)
        {
            bool isOff = !wholeScene && _service.ScenesForCurrentRoom().Exists(s => s.Entries.Exists(e => e.IsOff && string.Equals(e.Id, entryId, StringComparison.Ordinal)));
            _ = RunSafeAsync(isOff ? () => Task.Run(_service.PersistScenes) : _service.PersistAndRefreshAsync);
            return;
        }

        _ = RunSafeAsync(() => Task.Run(async () =>
        {
            if (wholeScene) await _service.PersistAndRefreshAsync(decorSceneId).ConfigureAwait(false);
            else _service.PersistScene(decorSceneId);
        }));
    }

    private async Task RunSafeAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Enregistrement du déplacement de PNJ échoué");
        }
    }

    private bool DrawGizmo(string id, ref Vector3 position, ref float rotation,
        ImGuizmoOperation operation, float controlScale = 1.5f)
    {
        if (!TryGetPatchedProjections(out var view, out var projection, out var cameraPosition)) return false;

        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetIO().DisplaySize;

        ImGuizmo.BeginFrame();
        ImGuizmo.SetDrawlist();
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.SetID((int)ImGui.GetID(id));
        ImGuizmo.Enable(true);
        
        float distance = MathF.Max(Vector3.Distance(cameraPosition, position), 0.1f);
        ImGuizmo.SetGizmoSizeClipSpace(Math.Clamp(controlScale / distance, 0.02f, 0.07f));
        ImGuizmo.SetRect(pos.X, pos.Y, size.X, size.Y);

        var translation = position;
        var euler = new Vector3(0f, rotation * (180f / MathF.PI), 0f);
        ImGuizmo.RecomposeMatrixFromComponents(ref translation.X, ref euler.X, ref _gizmoScale.X, ref _gizmoMatrix.M11);

        var snap = Vector3.Zero;
        bool modified = Manipulate(ref view.M11, ref projection.M11, operation, ImGuizmoMode.Local, ref _gizmoMatrix.M11, ref snap.X);
        if (modified)
        {
            position = new Vector3(_gizmoMatrix.M41, _gizmoMatrix.M42, _gizmoMatrix.M43);
            rotation = MathF.Atan2(_gizmoMatrix.M31, _gizmoMatrix.M33);
        }

        ImGuizmo.SetID(-1);
        return modified;
    }

    private static unsafe bool Manipulate(ref float view, ref float projection, ImGuizmoOperation op,
        ImGuizmoMode mode, ref float matrix, ref float snap)
    {
        fixed (float* v = &view, p = &projection, m = &matrix, s = &snap)
        {
            return ImGuizmo.Manipulate(v, p, op, mode, m, null, s, null, null);
        }
    }
    
    private static unsafe bool TryGetPatchedProjections(out Matrix4x4 view, out Matrix4x4 projection, out Vector3 cameraPosition)
    {
        view = default;
        projection = default;
        cameraPosition = default;

        var manager = CameraManager.Instance();
        if (manager == null) return false;
        var active = manager->GetActiveCamera();
        if (active == null) return false;

        var sceneCamera = &active->CameraBase.SceneCamera;
        var renderCamera = sceneCamera->RenderCamera;
        if (renderCamera == null) return false;

        view = sceneCamera->ViewMatrix;
        projection = renderCamera->ProjectionMatrix;

        float far = renderCamera->FarPlane;
        float near = renderCamera->NearPlane;
        float clip = far / (far - near);
        projection.M43 = -(clip * near);
        projection.M33 = -((far + near) / (far - near));
        view.M44 = 1f;

        cameraPosition = new Vector3(sceneCamera->Position.X, sceneCamera->Position.Y, sceneCamera->Position.Z);
        return true;
    }
}
