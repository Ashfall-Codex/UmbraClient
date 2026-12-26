using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Pictomancy;
using System.Numerics;
using System.Reflection;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.Modules.ChatPlus.Services;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Services.Rendering;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using GameVector3 = FFXIVClientStructs.FFXIV.Common.Math.Vector3;

namespace UmbraSync.Modules.ChatPlus.UI;

public sealed class TargetingIndicatorOverlay : WindowMediatorSubscriberBase
{
    public const int MinSize = 16;
    public const int MaxSize = 64;
    public const int MaxHeight = 120;
    private const string EyesResource = "UmbraSync.Modules.ChatPlus.Images.targeting-eyes.png";
    private const string EyeResource = "UmbraSync.Modules.ChatPlus.Images.targeting-eye.png";
    private const long PreviewDurationMs = 500;
    private static readonly PctDrawHints Hints = new() { DefaultParams = new PctDxParams { OccludedAlpha = 0.35f } };
    private static long _previewUntilTick;

    private readonly UmbraConfigService _configService;
    private readonly ITextureProvider _textureProvider;
    private readonly IClientState _clientState;
    private readonly IObjectTable _objectTable;
    private readonly IGameGui _gameGui;
    private readonly ICondition _condition;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly PictomancyService _pictomancy;
    private readonly List<Vector3> _anchors = [];

    public TargetingIndicatorOverlay(ILogger<TargetingIndicatorOverlay> logger, MareMediator mediator, PerformanceCollectorService performanceCollectorService,
        UmbraConfigService configService, ITextureProvider textureProvider, IClientState clientState, IObjectTable objectTable, IGameGui gameGui,
        ICondition condition, DalamudUtilService dalamudUtil, PictomancyService pictomancy)
        : base(logger, mediator, "###UmbraSyncTargetingIndicator", performanceCollectorService)
    {
        _configService = configService;
        _textureProvider = textureProvider;
        _clientState = clientState;
        _objectTable = objectTable;
        _gameGui = gameGui;
        _condition = condition;
        _dalamudUtil = dalamudUtil;
        _pictomancy = pictomancy;

        RespectCloseHotkey = false;
        IsOpen = true;
        Flags |= ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav;
    }

    public static bool IsPreviewing => Environment.TickCount64 < _previewUntilTick;

    public static void StopPreview() => _previewUntilTick = 0;

    public static void KeepPreview() => _previewUntilTick = Environment.TickCount64 + PreviewDurationMs;

    public override bool DrawConditions()
    {
        _anchors.Clear();
        if (!_configService.Current.TargetingIndicatorEnabled || !_clientState.IsLoggedIn)
            return false;

        _pictomancy.EnsureInitialized();

        if (_clientState.IsPvP
            || _dalamudUtil.IsInCombat
            || _clientState.IsGPosing
            || _dalamudUtil.IsInGpose
            || _dalamudUtil.IsUiHidden
            || _condition[ConditionFlag.OccupiedInCutSceneEvent]
            || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78]
            || _condition[ConditionFlag.BetweenAreas]
            || _condition[ConditionFlag.BetweenAreas51])
            return false;

        CollectAnchors();
        return _anchors.Count > 0;
    }

    protected override void DrawInternal()
    {
        var config = _configService.Current;
        var resource = config.TargetingIndicatorStyle == TargetingIndicatorStyle.Eye ? EyeResource : EyesResource;
        var icon = _textureProvider.GetFromManifestResource(Assembly.GetExecutingAssembly(), resource).GetWrapOrDefault();
        if (icon == null) return;

        var size = Math.Clamp(config.TargetingIndicatorSize, MinSize, MaxSize) * ImGuiHelpers.GlobalScale;
        var height = Math.Clamp(config.TargetingIndicatorHeight, 0, MaxHeight) * ImGuiHelpers.GlobalScale;
        var offset = new Vector2(0f, -height - (size / 2f));

        if (_pictomancy.EnsureInitialized())
        {
            using var scene = PctService.Draw(ImGui.GetBackgroundDrawList(ImGui.GetMainViewport()), Hints);
            if (scene == null) return;
            foreach (var anchor in _anchors)
                scene.AddSprite(icon, anchor, new Vector2(size), offset);
            return;
        }

        DrawFlat(icon, size, offset);
    }

    private void DrawFlat(IDalamudTextureWrap icon, float size, Vector2 offset)
    {
        var drawList = ImGui.GetBackgroundDrawList(ImGui.GetMainViewport());
        foreach (var anchor in _anchors)
        {
            if (!_gameGui.WorldToScreen(anchor, out var screen)) continue;
            var topLeft = screen + offset - new Vector2(size / 2f);
            drawList.AddImage(icon.Handle, topLeft, topLeft + new Vector2(size));
        }
    }

    private void CollectAnchors()
    {
        var self = _objectTable.LocalPlayer;
        if (self == null) return;

        var selfId = self.GameObjectId;
        for (var i = TargetingIndicatorRules.FirstOtherPlayerIndex; i < TargetingIndicatorRules.PlayerIndexEnd; i += TargetingIndicatorRules.PlayerIndexStep)
        {
            var other = _objectTable[i];
            if (other == null) continue;
            if (TargetingIndicatorRules.IsWatching(i, other.EntityId, other.ObjectKind == ObjectKind.Pc, other.TargetObjectId, selfId))
                AddAnchor(other.Address);
        }

        if (IsPreviewing)
            AddAnchor(self.Address);
    }

    private unsafe void AddAnchor(nint address)
    {
        if (address == nint.Zero) return;
        GameVector3 position = default;
        ((GameObjectStruct*)address)->GetNamePlateWorldPosition(&position);
        _anchors.Add(new Vector3(position.X, position.Y, position.Z));
    }
}
