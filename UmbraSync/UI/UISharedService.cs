using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using UmbraSync.FileCache;
using UmbraSync.Interop.Ipc;
using UmbraSync.MareConfiguration;
using UmbraSync.MareConfiguration.Models;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.Models;
using UmbraSync.Localization;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.UI.Components;

using UmbraSync.Modules;
namespace UmbraSync.UI;

public partial class UiSharedService : DisposableMediatorSubscriberBase
{
    public const string TooltipSeparator = "--SEP--";
    public static string DoubleNewLine => Environment.NewLine + Environment.NewLine;

    public static readonly ImGuiWindowFlags PopupWindowFlags = ImGuiWindowFlags.NoResize |
                                               ImGuiWindowFlags.NoScrollbar |
                                           ImGuiWindowFlags.NoScrollWithMouse;

    public const float ContentFontScale = 0.92f;
    public const float ListCardHeight = 76f;

    public static readonly Vector4 DefaultAccentColor = new(0x96 / 255f, 0x45 / 255f, 0xE6 / 255f, 1f);
    public static Vector4 AccentColor => ProfileAccent is { } accent ? accent.Rgb : WarningTint(DefaultAccentColor);
    public static Vector4 AccentHoverColor => ThemeButtonHovered;
    public static Vector4 AccentActiveColor => AccentHoverColor;
    public static readonly Vector4 ThemeWindowBg = new(0.11f, 0.11f, 0.11f, 1f);
    public static readonly Vector4 ThemeChildBg = new(0f, 0f, 0f, 0f);
    public static Vector4 ThemeBorder => ThemeTint(new(0x38 / 255f, 0x29 / 255f, 0x52 / 255f, 1f));
    public static Vector4 ThemeTitleBar => ThemeTint(new(0x2A / 255f, 0x1F / 255f, 0x3D / 255f, 1f));
    public static Vector4 ThemeSeparator => ThemeTint(new(0x38 / 255f, 0x29 / 255f, 0x52 / 255f, 0.60f));
    public static Vector4 ThemeFrameBg => ThemeTint(new(0.16f, 0.15f, 0.18f, 1f));
    public static Vector4 ThemeFrameBgHovered => ThemeTint(new(0x38 / 255f, 0x29 / 255f, 0x52 / 255f, 0.7f));
    public static Vector4 ThemeFrameBgActive => ThemeTint(new(0x4A / 255f, 0x36 / 255f, 0x68 / 255f, 1f));
    public static Vector4 ThemeButtonBg => ThemeTint(new(0x2A / 255f, 0x1F / 255f, 0x3D / 255f, 1f));
    public static Vector4 ThemeButtonHovered => ThemeTint(new(0x38 / 255f, 0x29 / 255f, 0x52 / 255f, 1f));
    public static Vector4 ThemeButtonActive => ThemeTint(new(0x4A / 255f, 0x36 / 255f, 0x68 / 255f, 1f));
    public static readonly Vector4 ThemeHeaderBg = new(0x1C / 255f, 0x1C / 255f, 0x1C / 255f, 1f);
    public static Vector4 ThemeHeaderHovered => ThemeTint(new(0x38 / 255f, 0x29 / 255f, 0x52 / 255f, 0.7f));
    public static Vector4 ThemeHeaderActive => ThemeTint(new(0x4A / 255f, 0x36 / 255f, 0x68 / 255f, 1f));
    public static readonly Vector4 ThemeScrollbarBg = new(0.08f, 0.08f, 0.08f, 0.50f);
    public static Vector4 ThemeScrollbarGrab => ThemeTint(new(0x38 / 255f, 0x29 / 255f, 0x52 / 255f, 1f));
    public static Vector4 ThemeScrollbarHover => ThemeTint(new(0x4A / 255f, 0x36 / 255f, 0x68 / 255f, 1f));
    public static Vector4 ThemeScrollbarActive => ThemeTint(new(0x5E / 255f, 0x45 / 255f, 0x80 / 255f, 1f));
    public static readonly Vector4 ThemeTabNormal = new(0x1C / 255f, 0x1C / 255f, 0x1C / 255f, 0.90f);
    public static Vector4 ThemeTabHovered => ThemeTint(new(0x38 / 255f, 0x29 / 255f, 0x52 / 255f, 1f));
    public static Vector4 ThemeTabActive => ThemeTint(new(0x4A / 255f, 0x36 / 255f, 0x68 / 255f, 1f));
    public static Vector4 ThemeHighlightBg => ThemeTint(new(0x96 / 255f, 0x45 / 255f, 0xE6 / 255f, 0.14f));
    public static Vector4 ThemePopupBg => ThemeTint(new(0.13f, 0.12f, 0.15f, 0.98f));
    public static Vector4 ThemeSelectedBg => ThemeTint(new(0x96 / 255f, 0x45 / 255f, 0xE6 / 255f, 0.32f));
    public static Vector4 ThemeTextAccent => ThemeTint(new(0x9B / 255f, 0x82 / 255f, 0xC0 / 255f, 1f));
    public static Vector4 ThemeRailHovered => ThemeTint(new(0x30 / 255f, 0x19 / 255f, 0x46 / 255f, 1f));
    public static readonly Vector4 ThemePrivacyAccent = new(0f, 0.2f, 0.6f, 1f);
    public static Vector4 ThemeNavText => ThemeTint(new(0.70f, 0.65f, 0.80f, 1f));
    public static Vector4 ThemeNavTextHovered => ThemeTint(new(0.90f, 0.85f, 1f, 1f));
    public static readonly Vector4 ThemeNavTextActive = new(1f, 1f, 1f, 1f);
    public static Vector4 ThemeRailActive => ThemeTint(new(0x50 / 255f, 0x17 / 255f, 0x83 / 255f, 1f));
    public static Vector4 ThemeSliderGrab => ThemeTint(new(0x96 / 255f, 0x45 / 255f, 0xE6 / 255f, 1f));
    public static Vector4 ThemeSliderGrabActive => ThemeTint(new(0xB4 / 255f, 0x6B / 255f, 0xFF / 255f, 1f));
    public static Vector4 ThemeCheckMark => ThemeTint(new(0xB4 / 255f, 0x6B / 255f, 0xFF / 255f, 1f));
    public static Vector4 ThemePresence => ThemeTint(new(0.63f, 0.25f, 1f, 1f));
    public static Vector4 ThemeAccentSoft => ThemeTint(new(0.75f, 0.5f, 1f, 1f));
    public static readonly Vector4 ThemeSwitchKnobOn = new(1f, 0.98f, 1f, 1f);
    public static readonly Vector4 ThemeSwitchKnobOff = new(0.70f, 0.68f, 0.74f, 1f);
    public static readonly Vector4 ThemeCapsule = new(0.09f, 0.09f, 0.11f, 0.72f);
    public static readonly Vector4 ThemeCapsuleHovered = new(0.15f, 0.15f, 0.17f, 0.85f);
    public static readonly Vector4 ThemeCapsulePressed = new(0.04f, 0.04f, 0.05f, 0.86f);
    public static Vector4 ThemeCapsuleBorder => WithAlpha(AccentColor, 0.70f);
    public static Vector4 ThemeCapsuleBorderHovered => WithAlpha(AccentColor, 1f);
    public static readonly Vector4 ThemeCapsuleLabel = new(1f, 1f, 1f, 1f);
    public static readonly Vector4 ThemeSuccess = new(0.19f, 0.82f, 0.35f, 1f);
    public static readonly Vector4 ThemeDestructive = new(1f, 0.27f, 0.23f, 1f);
    public static readonly Vector4 ThemeBlocking = new(0.78f, 0.16f, 0.16f, 1f);
    public static Vector4 ThemeCardBorder => WithAlpha(AccentColor, 0.45f);
    public static Vector4 ThemeCardBg => WithAlpha(ThemeButtonBg, CardAlpha());
    public static readonly Vector4 ThemeVisible = new(0.4f, 0.75f, 1f, 1f);
    public static readonly Vector4 ThemeOnline = new(0.4f, 0.9f, 0.4f, 1f);
    public static readonly Vector4 ThemeListCard = new(1f, 1f, 1f, 0.045f);
    public static readonly Vector4 ThemeListButtonHovered = new(1f, 1f, 1f, 0.18f);
    public const int ThemeColorCount = 27;
    public const int ThemeStyleVarCount = 5;

    public const float RadiusWindow = 10f;
    public const float RadiusCard = 6f;
    public const float RadiusControl = 4f;
    private const float WarningHue = 25f / 360f;
    private const float WarningSaturationBoost = 1.15f;
    private const float WarningDarken = 0.88f;
    private const float WarningPeriodMs = 2000f;
    private static bool OffMainServer { get; set; }
    
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct ProfileAccentState(Vector4 Rgb, float Hue, float SaturationFactor, int Frame);

    private static ProfileAccentState? ProfileAccentValue { get; set; }

    private static ProfileAccentState? ProfileAccent
        => ProfileAccentValue is { } accent && accent.Frame == ImGui.GetFrameCount() ? accent : null;

    public static void BeginProfileAccent(string? hex)
    {
        if (!TryHexToVector4(hex, out var color))
        {
            ProfileAccentValue = null;
            return;
        }

        float max = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        float min = MathF.Min(color.X, MathF.Min(color.Y, color.Z));
        float delta = max - min;
        float hue = 0f, saturation = 0f, value = 0f;
        ImGui.ColorConvertRGBtoHSV(color.X, color.Y, color.Z, ref hue, ref saturation, ref value);
        float factor = delta < 0.0001f ? 0f : saturation / DefaultAccentSaturation;
        ProfileAccentValue = new ProfileAccentState(color, hue, factor, ImGui.GetFrameCount());
    }

    public static void EndProfileAccent() => ProfileAccentValue = null;

    public static ProfileAccentScope PushProfileAccent(string? hex) => new(hex);

    public readonly struct ProfileAccentScope : IDisposable
    {
        private readonly ProfileAccentState? _previous;

        internal ProfileAccentScope(string? hex)
        {
            _previous = ProfileAccentValue;
            BeginProfileAccent(hex);
        }

        public void Dispose() => ProfileAccentValue = _previous;
    }

    private static float DefaultAccentSaturation
    {
        get
        {
            float max = MathF.Max(DefaultAccentColor.X, MathF.Max(DefaultAccentColor.Y, DefaultAccentColor.Z));
            float min = MathF.Min(DefaultAccentColor.X, MathF.Min(DefaultAccentColor.Y, DefaultAccentColor.Z));
            return (max - min) / max;
        }
    }
    
    public static ImRaii.ColorDisposable PushThemeContentColors()
        => ImRaii.PushColor(ImGuiCol.Border, ThemeBorder)
            .Push(ImGuiCol.Separator, ThemeSeparator)
            .Push(ImGuiCol.FrameBg, ThemeFrameBg)
            .Push(ImGuiCol.FrameBgHovered, ThemeFrameBgHovered)
            .Push(ImGuiCol.FrameBgActive, ThemeFrameBgActive)
            .Push(ImGuiCol.Button, ThemeButtonBg)
            .Push(ImGuiCol.ButtonHovered, ThemeButtonHovered)
            .Push(ImGuiCol.ButtonActive, ThemeButtonActive)
            .Push(ImGuiCol.Header, ThemeHeaderBg)
            .Push(ImGuiCol.HeaderHovered, ThemeHeaderHovered)
            .Push(ImGuiCol.HeaderActive, ThemeHeaderActive)
            .Push(ImGuiCol.SliderGrab, ThemeSliderGrab)
            .Push(ImGuiCol.SliderGrabActive, ThemeSliderGrabActive)
            .Push(ImGuiCol.CheckMark, ThemeCheckMark)
            .Push(ImGuiCol.Tab, ThemeTabNormal)
            .Push(ImGuiCol.TabHovered, ThemeTabHovered)
            .Push(ImGuiCol.TabActive, ThemeTabActive);

    private static Vector4 ThemeTint(Vector4 color)
        => ProfileAccent is { } accent ? RecolorToAccent(color, accent) : WarningTint(color);

    private static Vector4 RecolorToAccent(Vector4 color, ProfileAccentState accent)
    {
        float max = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        float min = MathF.Min(color.X, MathF.Min(color.Y, color.Z));
        float delta = max - min;
        if (delta < 0.0001f) return color;

        float saturation = Math.Clamp(delta / max * accent.SaturationFactor, 0f, 1f);
        float r = 0f, g = 0f, b = 0f;
        ImGui.ColorConvertHSVtoRGB(accent.Hue, saturation, max, ref r, ref g, ref b);
        return new Vector4(r, g, b, color.W);
    }

    private static Vector4 WarningTint(Vector4 color)
    {
        if (!OffMainServer) return color;
        float blend = WarningBlend();
        return blend <= 0f ? color : Vector4.Lerp(color, ToWarningHue(color), blend);
    }

    private static float WarningBlend()
    {
        float phase = (Environment.TickCount64 % (long)WarningPeriodMs) / WarningPeriodMs;
        float wave = 0.5f - (0.5f * MathF.Cos(phase * MathF.Tau));
        float edge = Math.Clamp((wave - 0.35f) / 0.3f, 0f, 1f);
        return edge * edge * (3f - (2f * edge));
    }

    private static Vector4 ToWarningHue(Vector4 color)
    {
        float max = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        float min = MathF.Min(color.X, MathF.Min(color.Y, color.Z));
        float delta = max - min;
        if (delta < 0.0001f) return color;

        float sourceSaturation = delta / max;
        float saturation = MathF.Min(1f, sourceSaturation * WarningSaturationBoost);
        float value = sourceSaturation >= 0.3f ? max * WarningDarken : max;
        float r = 0f, g = 0f, b = 0f;
        ImGui.ColorConvertHSVtoRGB(WarningHue, saturation, value, ref r, ref g, ref b);
        return new Vector4(r, g, b, color.W);
    }

    public enum GlassLevel
    {
        Regular,
        Clear,
        Opaque
    }

    private static UmbraConfigService? _glassConfig;
    private static void AttachGlassConfig(UmbraConfigService configService) => _glassConfig = configService;
    private static void DetachGlassConfig() => _glassConfig = null;
    public const float MinOpacity = 0.30f;
    public const float MaxGlassOpacity = 1f;
    private const float MinBlurStrength = 1f;
    private const float MaxBlurStrength = 4.5f;
    private const float BlurFadeRange = 0.25f;
    private const float MinResolvedAlpha = 0.18f;

    public static BackdropBlur? Backdrop { get; set; }
    private static float GlassSetting => Math.Clamp(_glassConfig?.Current.UiGlass ?? 1f, 0f, 1f);

    public static float GlassOpacity
    {
        get
        {
            if (_glassConfig is null) return 1f;
            return MinOpacity + (MaxGlassOpacity - MinOpacity) * GlassSetting;
        }
    }

    public static float BlurStrength => MinBlurStrength + (MaxBlurStrength - MinBlurStrength) * GlassSetting;
    public static float BlurOpacity => _glassConfig is null ? 0f : Math.Clamp(GlassSetting / BlurFadeRange, 0f, 1f);

    public static float GlassFromOpacity(float opacity)
        => Math.Clamp((opacity - MinOpacity) / (MaxGlassOpacity - MinOpacity), 0f, 1f);

    public static Vector4 WithAlpha(Vector4 color, float alpha) => color with { W = alpha };

    /// <summary>
    /// En GPose et sur activation explicite, le matériau passe en Clair : c'est le seul
    /// contexte qui réunit les trois conditions — fond volontairement visible,
    /// assombrissement acceptable, contrôles peu nombreux.
    /// </summary>
    public static GlassLevel ResolveGlassLevel(GlassLevel requested)
    {
        if (requested != GlassLevel.Regular) return requested;

        UmbraConfigService? cfg = _glassConfig;
        return cfg is not null && cfg.Current.UiClearGlassInGpose && ClearGlassContextActive
            ? GlassLevel.Clear
            : GlassLevel.Regular;
    }

    /// <summary>Renseigné par le service d'interface : évite de dépendre de Dalamud ici.</summary>
    public static bool ClearGlassContextActive { get; set; }

    public static float GlassAlpha(GlassLevel level)
    {
        float baseAlpha = level switch
        {
            GlassLevel.Clear => 0.55f,
            GlassLevel.Opaque => 1f,
            _ => 1f,
        };

        if (level == GlassLevel.Opaque) return 1f;
        return Math.Clamp(baseAlpha * GlassOpacity, MinResolvedAlpha, 1f);
    }
    
    // Plus la fenêtre est transparente, plus la carte se densifie : le contenu reste lisible
    // quelle que soit la scène derrière.
    public static float CardAlpha(GlassLevel level = GlassLevel.Regular)
    {
        float window = GlassAlpha(level);
        return Math.Clamp(0.45f + (1f - window) * 0.45f, 0f, 1f);
    }

    public static void DrawWindowGlass(GlassLevel level = GlassLevel.Regular, bool useBackdropBlur = true)
    {
        if (level == GlassLevel.Opaque) return;

        float alpha = GlassAlpha(ResolveGlassLevel(level));
        if (alpha >= 1f) return;

        var pos = ImGui.GetWindowPos();
        var max = pos + ImGui.GetWindowSize();
        float rounding = RadiusWindow * ImGuiHelpers.GlobalScale;
        float blurOpacity = BlurOpacity;
        if (useBackdropBlur && blurOpacity > 0f && Backdrop is { } backdrop)
        {
            backdrop.EnsureRendered();
            backdrop.DrawBehind(pos, max, rounding, blurOpacity);
        }

        DrawGlassSheen(ImGui.GetWindowDrawList(), pos, max, rounding, alpha);
    }

    public static void DrawGlassSheen(ImDrawListPtr drawList, Vector2 min, Vector2 max, float rounding, float alpha)
    {
        if (alpha <= 0f) return;

        float height = max.Y - min.Y;
        if (height <= 2f || max.X - min.X <= 2f) return;

        var mid = new Vector2(max.X, min.Y + height * 0.42f);
        uint lit = Color(new Vector4(1f, 1f, 1f, 0.05f * alpha));
        uint off = Color(new Vector4(1f, 1f, 1f, 0f));

        drawList.PushClipRect(min, max, true);
        drawList.AddRectFilledMultiColor(min, mid, lit, lit, off, off);
        drawList.PopClipRect();

        float inset = Math.Min(rounding, (max.X - min.X) / 2f);
        drawList.AddLine(
            new Vector2(min.X + inset, min.Y + 0.5f),
            new Vector2(max.X - inset, min.Y + 0.5f),
            Color(new Vector4(1f, 1f, 1f, 0.14f * alpha)),
            1f);
    }

    public readonly FileDialogManager FileDialogManager;

    private const string _notesEnd = "##MARE_SYNCHRONOS_USER_NOTES_END##";

    private const string _notesStart = "##MARE_SYNCHRONOS_USER_NOTES_START##";

    private readonly ApiController _apiController;

    private readonly CacheMonitor _cacheMonitor;

    private readonly UmbraConfigService _configService;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly IpcManager _ipcManager;
    private readonly ITextureProvider _textureProvider;
    public ITextureProvider TextureProvider => _textureProvider;
    private readonly Dictionary<string, object> _selectedComboItems = new(StringComparer.Ordinal);
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private static readonly Stack<float> _fontScaleStack = new();
    private static float _currentWindowFontScale = 1f;
    private const float ListZoomCompact = 0.88f;
    private const float ListZoomLarge = 1.18f;
    private static IFontHandle? _listFontCompact;
    private static IFontHandle? _listFontLarge;
    private static int _listZoomDepth;

    private StorageFolderIssue _cacheDirectoryIssue = StorageFolderIssue.None;

    private bool _customizePlusExists;

    private readonly IDalamudPluginInterface _pluginInterface;

    private bool _glamourerExists;
    private string _glamourerUnavailableReason = string.Empty;

    private bool _heelsExists;

    private bool _honorificExists;
    private bool _moodlesExists;
    private bool _penumbraExists;
    private bool _petNamesExists;
    private bool _brioExists;
    private bool _stagehandExists;
    private string _stagehandUnavailableReason = string.Empty;
    private bool _chatTwoExists;
    private bool _chatProximityExists;
    private bool _chatAlertExists;
    private bool _simpleTweaksExists;
    private bool _questRebornExists;
    private bool _aRealmRepopulatedExists;
    public bool ChatTwoExists => _chatTwoExists;
    public bool ExternalNameColorPluginExists => _chatAlertExists || _simpleTweaksExists;

    private int _serverSelectionIndex = -1;

    public IModuleRegistry Modules { get; }

    public UiSharedService(ILogger<UiSharedService> logger, IpcManager ipcManager, ApiController apiController,
        CacheMonitor cacheMonitor, FileDialogManager fileDialogManager,
        UmbraConfigService configService, DalamudUtilService dalamudUtil, IDalamudPluginInterface pluginInterface,
        ITextureProvider textureProvider,
        ServerConfigurationManager serverManager, ProfileImageTextureCache profileTextures, MareMediator mediator,
        IModuleRegistry moduleRegistry) : base(logger, mediator)
    {
        ProfileTextures = profileTextures;
        Modules = moduleRegistry;
        _ipcManager = ipcManager;
        _apiController = apiController;
        _cacheMonitor = cacheMonitor;
        FileDialogManager = fileDialogManager;
        _configService = configService;
        AttachGlassConfig(configService);
        _dalamudUtil = dalamudUtil;
        _textureProvider = textureProvider;
        _serverConfigurationManager = serverManager;
        _pluginInterface = pluginInterface;

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, (_) =>
        {
            ClearGlassContextActive = _dalamudUtil.IsInGpose;
            OffMainServer = !ServerConfigurationManager.IsMainServer(_serverConfigurationManager.CurrentServer);
            _penumbraExists = _ipcManager.Penumbra.APIAvailable;
            _glamourerExists = _ipcManager.Glamourer.APIAvailable;
            _glamourerUnavailableReason = _glamourerExists ? string.Empty : _ipcManager.Glamourer.DescribeUnavailability();
            _customizePlusExists = _ipcManager.CustomizePlus.APIAvailable;
            _heelsExists = _ipcManager.Heels.APIAvailable;
            _honorificExists = _ipcManager.Honorific.APIAvailable;
            _petNamesExists = _ipcManager.PetNames.APIAvailable;
            _moodlesExists = _ipcManager.Moodles.APIAvailable;
            _brioExists = _ipcManager.Brio.APIAvailable;
            _stagehandExists = _ipcManager.Stagehand.APIAvailable;
            _stagehandUnavailableReason = _stagehandExists ? string.Empty : _ipcManager.Stagehand.DescribeUnavailability();
            _chatTwoExists = Services.PluginWatcherService.GetInitialPluginState(pluginInterface, "ChatTwo")?.IsLoaded ?? false;
            _chatProximityExists = Services.PluginWatcherService.GetInitialPluginState(pluginInterface, "ChatProximity")?.IsLoaded ?? false;
            _chatAlertExists = Services.PluginWatcherService.GetInitialPluginState(pluginInterface, "ChatAlerts")?.IsLoaded ?? false;
            _simpleTweaksExists = Services.PluginWatcherService.GetInitialPluginState(pluginInterface, "SimpleTweaksPlugin")?.IsLoaded ?? false;
            _questRebornExists = Services.PluginWatcherService.GetInitialPluginState(pluginInterface, "AQuestReborn")?.IsLoaded ?? false;
            _aRealmRepopulatedExists = Services.PluginWatcherService.GetInitialPluginState(pluginInterface, "ARealmRepopulated")?.IsLoaded ?? false;
        });

        // Police du jeu plutôt que NotoSansCjkMedium : ce dernier copie ~18 Mo de TTF en mémoire native pour du texte latin.
        UidFont = pluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, 27f));
        GameFont = pluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(new(GameFontFamilyAndSize.Axis12));
        IconFont = pluginInterface.UiBuilder.IconFontFixedWidthHandle;
        // Icône construite directement à grande taille : agrandir la petite par échelle de police la rend pixelisée.
        LargeIconFont = pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e =>
            e.OnPreBuild(tk => tk.AddFontAwesomeIconFont(new SafeFontConfig { SizePx = 44f })));
        // Taille négative : multiple de la police par défaut choisie dans Dalamud.
        SetListFonts(
            pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk => tk.AddDalamudDefaultFont(-ListZoomCompact))),
            pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk => tk.AddDalamudDefaultFont(-ListZoomLarge))));
    }

    public ApiController ApiController => _apiController;

    public string? StagehandRequirement => _ipcManager.Stagehand.DescribeRequirement();

    // Plugin chargé comme dev plugin. Volontairement pas IsTesting : le canal testing, ce sont de vrais joueurs sur la prod.
    public bool IsDevBuild => _pluginInterface.IsDev;
    public void OpenPluginUpdates() => _pluginInterface.OpenPluginInstallerTo(PluginInstallerOpenKind.UpdateablePlugins);

    public bool EditTrackerPosition { get; set; }

    public IFontHandle GameFont { get; init; }
    public IReadOnlyList<(string Name, bool Exists, string? HintKey)> GetOptionalPluginStates() =>
    [
        ("SimpleHeels", _heelsExists, null),
        ("Customize+", _customizePlusExists, null),
        ("Honorific", _honorificExists, null),
        ("PetNicknames", _petNamesExists, null),
        ("Moodles", _moodlesExists, null),
        ("Brio", _brioExists, null),
        ("A Quest Reborn", _questRebornExists, null),
        ("A Realm Repopulated", _aRealmRepopulatedExists, null),
        ("Stagehand", _stagehandExists, _ipcManager.Stagehand.IsOutdated ? _ipcManager.Stagehand.UnavailabilityKey : "Settings.Plugins.Stagehand.Hint"),
    ];

    public IReadOnlyList<(string Name, bool Exists, string? HintKey)> GetDetectedPluginStates() =>
    [
        ("Chat2", _chatTwoExists, "Settings.Plugins.Chat2.Hint"),
        ("Chat Proximity", _chatProximityExists, "Settings.Plugins.ChatProximity.Hint"),
        ("ChatAlert", _chatAlertExists, "Settings.Plugins.ChatAlert.Hint"),
        ("SimpleTweaks", _simpleTweaksExists, "Settings.Plugins.SimpleTweaks.Hint"),
    ];

    public bool PenumbraAvailable => _penumbraExists;
    public bool GlamourerAvailable => _glamourerExists;
    public bool MandatoryPluginsAvailable => _penumbraExists && _glamourerExists;
    public bool HasValidPenumbraModPath => !(_ipcManager.Penumbra.ModDirectory ?? string.Empty).IsNullOrEmpty() && Directory.Exists(_ipcManager.Penumbra.ModDirectory);

    public IFontHandle IconFont { get; init; }
    public IFontHandle LargeIconFont { get; init; }
    public bool IsInGpose => _dalamudUtil.IsInGpose;

    public string PlayerName => _dalamudUtil.GetPlayerName();

    public IFontHandle UidFont { get; init; }
    public UmbraConfigService ConfigService => _configService;
    public Dictionary<ushort, string> WorldData => _dalamudUtil.WorldData.Value;

    public uint WorldId => _dalamudUtil.GetHomeWorldId();

    public static string GetInitials(string name)
    {
        var parts = name.Split([' ', '-', '\''], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var letters = parts.Where(p => char.IsLetter(p[0])).Select(p => char.ToUpperInvariant(p[0])).Take(2).ToArray();
        return new string(letters);
    }

    public static IDisposable PushTooltipStyle()
    {
        float scale = ImGuiHelpers.GlobalScale;
        var scope = new TooltipStyleScope();
        scope.Add(ImRaii.PushColor(ImGuiCol.PopupBg, WithAlpha(ThemeWindowBg, 0.97f)));
        scope.Add(ImRaii.PushColor(ImGuiCol.Border, AccentColor with { W = 0.6f }));
        scope.Add(ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(9f, 7f) * scale));
        scope.Add(ImRaii.PushStyle(ImGuiStyleVar.PopupRounding, 8f * scale));
        scope.Add(ImRaii.PushStyle(ImGuiStyleVar.PopupBorderSize, 1f * scale));
        return scope;
    }

    private sealed class TooltipStyleScope : IDisposable
    {
        private readonly List<IDisposable> _scopes = [];

        public void Add(IDisposable scope) => _scopes.Add(scope);

        public void Dispose()
        {
            for (int i = _scopes.Count - 1; i >= 0; i--)
                _scopes[i].Dispose();
        }
    }

    public static void AttachToolTip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            using var tooltipStyle = PushTooltipStyle();
            using var tooltipFont = PushPopupFont();
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 35f);
            if (text.Contains(TooltipSeparator, StringComparison.Ordinal))
            {
                var splitText = text.Split(TooltipSeparator, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < splitText.Length; i++)
                {
                    ImGui.TextUnformatted(splitText[i]);
                    if (i != splitText.Length - 1) ImGui.Separator();
                }
            }
            else
            {
                ImGui.TextUnformatted(text);
            }
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
    }

    public void DrawMoodlesAtAGlance(string? moodlesJson, float iconHeight = 24f)
    {
        var moodles = MoodleStatusInfo.ParseMoodles(moodlesJson);
        if (moodles.Count == 0) return;

        var availableWidth = ImGui.GetContentRegionAvail().X;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var scaledHeight = iconHeight * ImGuiHelpers.GlobalScale;

        // Pre-load wraps and calculate display sizes respecting aspect ratio
        var items = new List<(MoodleStatusInfo moodle, ImTextureID handle, Vector2 size)>();
        float totalWidth = 0f;
        foreach (var moodle in moodles)
        {
            if (moodle.IconID <= 0) continue;
            var wrap = _textureProvider.GetFromGameIcon(new Dalamud.Interface.Textures.GameIconLookup((uint)moodle.IconID)).GetWrapOrEmpty();
            if (wrap.Handle == IntPtr.Zero) continue;
            var aspect = wrap.Height > 0 ? (float)wrap.Width / wrap.Height : 1f;
            var displaySize = new Vector2(scaledHeight * aspect, scaledHeight);
            items.Add((moodle, wrap.Handle, displaySize));
            totalWidth += displaySize.X;
        }
        if (items.Count == 0) return;

        totalWidth += (items.Count - 1) * spacing;
        var baseX = ImGui.GetCursorPosX();
        var startX = baseX + (availableWidth - totalWidth) / 2f;
        if (startX < baseX) startX = baseX;

        ImGui.SetCursorPosX(startX);

        for (int i = 0; i < items.Count; i++)
        {
            var (moodle, handle, size) = items[i];

            if (i > 0)
                ImGui.SameLine();

            ImGui.Image(handle, size);

            DrawMoodleTooltip(moodle);
        }
    }

    public static string ByteToString(long bytes, bool addSuffix = true)
    {
        _ = addSuffix;
        double dblSByte = bytes / 1048576.0;
        if (dblSByte > 0.0 && dblSByte < 0.01)
            dblSByte = 0.01;
        return $"{dblSByte:0.00} MiB";
    }

    public static string TrisToString(long tris)
    {
        return tris > 1000 ? $"{tris / 1000.0:0.0}k" : $"{tris}";
    }

    public static void CenterNextWindow(float width, float height, ImGuiCond cond = ImGuiCond.None)
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(new Vector2(center.X - width / 2, center.Y - height / 2), cond);
    }

    public static uint Color(byte r, byte g, byte b, byte a)
    { uint ret = a; ret <<= 8; ret += b; ret <<= 8; ret += g; ret <<= 8; ret += r; return ret; }

    public static uint Color(Vector4 color)
    {
        uint ret = (byte)(color.W * 255);
        ret <<= 8;
        ret += (byte)(color.Z * 255);
        ret <<= 8;
        ret += (byte)(color.Y * 255);
        ret <<= 8;
        ret += (byte)(color.X * 255);
        return ret;
    }

    public static void ColorText(string text, Vector4 color)
    {
        using var raiicolor = ImRaii.PushColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
    }

    public static void ColorTextWrapped(string text, Vector4 color, float wrapPos = 0)
    {
        using var raiicolor = ImRaii.PushColor(ImGuiCol.Text, color);
        TextWrapped(text, wrapPos);
    }

    public static string SanitizeOneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var s = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        while (s.Contains("  ", StringComparison.Ordinal))
            s = s.Replace("  ", " ", StringComparison.Ordinal);
        return s.Trim();
    }

    public static string TruncateToWidth(string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || ImGui.CalcTextSize(text).X <= maxWidth) return text;
        var ellipsis = "...";
        var ellipsisW = ImGui.CalcTextSize(ellipsis).X;
        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (ImGui.CalcTextSize(text[..mid]).X + ellipsisW <= maxWidth) lo = mid;
            else hi = mid - 1;
        }
        return lo > 0 ? text[..lo].TrimEnd() + ellipsis : ellipsis;
    }

    public static void DrawLogoPlaceholder(Vector2 topLeft, float size, float rounding, FontAwesomeIcon icon)
    {
        var dl = ImGui.GetWindowDrawList();
        var bg = AccentColor;
        bg.W = 0.18f;
        var border = AccentColor;
        border.W = 0.55f;
        var max = topLeft + new Vector2(size, size);
        dl.AddRectFilled(topLeft, max, ImGui.ColorConvertFloat4ToU32(bg), rounding);
        dl.AddRect(topLeft, max, ImGui.ColorConvertFloat4ToU32(border), rounding);

        var savedCursor = ImGui.GetCursorScreenPos();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var iconStr = icon.ToIconString();
            var iconSize = ImGui.CalcTextSize(iconStr);
            var center = topLeft + new Vector2(size, size) * 0.5f;
            ImGui.SetCursorScreenPos(center - iconSize * 0.5f);
            ImGui.TextColored(AccentColor, iconStr);
        }
        ImGui.SetCursorScreenPos(savedCursor);
    }

    public static void DrawCategoryPill(string catName)
    {
        var padX = 6f * ImGuiHelpers.GlobalScale;
        var padY = 1f * ImGuiHelpers.GlobalScale;
        var textSize = ImGui.CalcTextSize(catName);
        var pillSize = new Vector2(textSize.X + padX * 2, textSize.Y + padY * 2);
        var dl = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var max = min + pillSize;
        var bg = AccentColor;
        bg.W = 0.18f;
        var border = AccentColor;
        border.W = 0.55f;
        var rounding = 4f * ImGuiHelpers.GlobalScale;
        dl.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(bg), rounding);
        dl.AddRect(min, max, ImGui.ColorConvertFloat4ToU32(border), rounding);
        ImGui.SetCursorScreenPos(min + new Vector2(padX, padY));
        ImGui.TextColored(AccentColor, catName);
        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(max.X + ImGui.GetStyle().ItemSpacing.X, min.Y + padY));
    }

    public static Vector4 HexToVector4(string hex)
        => TryHexToVector4(hex, out var color) ? color : AccentColor;

    public static bool TryHexToVector4(string? hex, out Vector4 color)
    {
        color = default;
        if (string.IsNullOrEmpty(hex)) return false;
        var span = hex.AsSpan();
        if (span[0] == '#') span = span[1..];
        if (span.Length != 6 || !uint.TryParse(span, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            return false;
        color = new Vector4(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);
        return true;
    }

    public async Task<string?> GetLocalHonorificAsync()
        => _ipcManager.Honorific.APIAvailable ? await _ipcManager.Honorific.GetTitle().ConfigureAwait(false) : null;

    public static (string Title, Vector4 Color)? ParseHonorific(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(base64));
            var root = doc.RootElement;
            var title = root.TryGetProperty("Title", out var t) ? t.GetString() : null;
            if (string.IsNullOrEmpty(title)) return null;

            var color = Vector4.One;
            if (root.TryGetProperty("Color", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                color = new Vector4(
                    (c.TryGetProperty("X", out var cx) || c.TryGetProperty("x", out cx)) ? cx.GetSingle() : 1f,
                    (c.TryGetProperty("Y", out var cy) || c.TryGetProperty("y", out cy)) ? cy.GetSingle() : 1f,
                    (c.TryGetProperty("Z", out var cz) || c.TryGetProperty("z", out cz)) ? cz.GetSingle() : 1f,
                    1f);
            }

            return (title, color);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // Lignes d'infos d'une carte de profil posées sur la bannière : couleur choisie par le joueur, gris sinon
    // (valeur absente ou invalide, puisqu'elle vient du profil d'un autre joueur).
    public static Vector4 ProfileCardTextColor(string? hex)
        => TryHexToVector4(hex, out var color) ? color : ImGuiColors.DalamudGrey;

    public static string Vector4ToHex(Vector4 color)
    {
        var r = (byte)Math.Clamp(color.X * 255f, 0, 255);
        var g = (byte)Math.Clamp(color.Y * 255f, 0, 255);
        var b = (byte)Math.Clamp(color.Z * 255f, 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    public static uint HexToUint(string hex)
    {
        if (string.IsNullOrEmpty(hex)) return 0;
        var span = hex.AsSpan();
        if (span.Length > 0 && span[0] == '#') span = span[1..];
        if (span.Length != 6 || !uint.TryParse(span, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            return 0;
        return rgb;
    }

    public static void DrawMoodleTooltip(Models.MoodleStatusInfo moodle)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) return;

        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 20f);

        var title = moodle.CleanTitle;
        if (!string.IsNullOrEmpty(title))
        {
            var typeColor = moodle.Type switch
            {
                0 => new Vector4(0.4f, 0.9f, 0.4f, 1f),
                1 => new Vector4(0.9f, 0.4f, 0.4f, 1f),
                _ => new Vector4(0.5f, 0.6f, 1f, 1f),
            };
            ImGui.TextColored(typeColor, title);
        }

        var desc = moodle.CleanDescription;
        if (!string.IsNullOrEmpty(desc))
            ImGui.TextUnformatted(desc);

        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    /// <summary>
    /// Choix du son joué quand ce pair vous cible : réglage global par défaut, silence, ou l'un des
    /// seize effets. Les lignes de paire directe et de membre de syncshell l'affichent à l'identique.
    /// </summary>
    public static void DrawTargetSoundOverrideCombo(UmbraConfigService mareConfig, string uid, string idPrefix)
    {
        var overrides = mareConfig.Current.PairTargetSoundOverrides;
        overrides.TryGetValue(uid, out var currentValue); // 0 si absent : pas de surcharge, on affiche « Par défaut »
        var hasOverride = overrides.ContainsKey(uid);

        string previewLabel;
        if (!hasOverride) previewLabel = Loc.Get("Settings.ChatTargetSound.Override.Default");
        else if (currentValue == 0) previewLabel = Loc.Get("Settings.ChatTargetSound.Override.Disabled");
        else previewLabel = string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.ChatTargetSound.SoundItem"), currentValue);

        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        if (!UiSharedService.BeginCombo(Loc.Get("Settings.ChatTargetSound.Override.Label") + idPrefix + uid, previewLabel))
            return;

        if (ImGui.Selectable(Loc.Get("Settings.ChatTargetSound.Override.Default"), !hasOverride))
        {
            overrides.Remove(uid);
            mareConfig.Save();
        }

        if (ImGui.Selectable(Loc.Get("Settings.ChatTargetSound.Override.Disabled"), hasOverride && currentValue == 0))
        {
            overrides[uid] = 0;
            mareConfig.Save();
        }

        for (var i = 1; i <= 16; i++)
        {
            var label = string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.ChatTargetSound.SoundItem"), i);
            if (ImGui.Selectable(label, hasOverride && currentValue == i))
            {
                overrides[uid] = i;
                mareConfig.Save();
            }
        }

        UiSharedService.EndCombo();
    }

   public static void DrawSpinner(Vector2 center, float radius, Vector4 color)
    {
        const int spokes = 8;
        var drawList = ImGui.GetWindowDrawList();
        int head = (int)(ImGui.GetTime() * spokes) % spokes;
        float inner = radius * 0.45f;
        float thickness = MathF.Max(1.5f, radius * 0.24f);
        var background = ThemeWindowBg with { W = 1f };
        for (int i = 0; i < spokes; i++)
        {
            float angle = (i / (float)spokes * MathF.Tau) - (MathF.PI / 2f);
            var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            int age = ((head - i) + spokes) % spokes;
            float intensity = 1f - (age / (float)spokes * 0.8f);
            uint spokeColor = ImGui.GetColorU32(Vector4.Lerp(background, color with { W = 1f }, intensity));
            var start = center + (direction * inner);
            var end = center + (direction * radius);
            drawList.AddLine(start, end, spokeColor, thickness);
            drawList.AddCircleFilled(start, thickness / 2f, spokeColor, 8);
            drawList.AddCircleFilled(end, thickness / 2f, spokeColor, 8);
        }
    }

    public static bool CtrlPressed() => (GetKeyState(0xA2) & 0x8000) != 0 || (GetKeyState(0xA3) & 0x8000) != 0;

    public static bool TryConsumeUiTask<T>(ref Task<T>? task, ILogger? logger, out T? result)
    {
        result = default;
        if (task is not { IsCompleted: true }) return false;

        var finished = task;
        task = null;

        if (finished.IsCompletedSuccessfully)
        {
            result = finished.Result;
            return true;
        }

        logger?.LogWarning(finished.Exception, "Appel serveur lancé depuis l'interface en échec");
        return true;
    }

    public static IDisposable PushFontScale(float scale)
    {
        var previous = _currentWindowFontScale;
        _fontScaleStack.Push(previous);
        if (Math.Abs(previous - scale) > float.Epsilon)
        {
            SetFontScale(scale);
        }

        return new FontScaleScope();
    }

    private sealed class FontScaleScope : IDisposable
    {
        public void Dispose()
        {
            if (_fontScaleStack.Count == 0) return;
            var previous = _fontScaleStack.Pop();
            if (Math.Abs(previous - _currentWindowFontScale) > float.Epsilon)
            {
                SetFontScale(previous);
            }
        }
    }

    // Taille des listes selon la fenêtre. Largeur totale, barre de défilement comprise : sinon son
    // apparition changerait la taille des lignes, donc la hauteur, et la liste oscillerait.
    public static float GetListZoom()
    {
        float width = ImGui.GetWindowSize().X / ImGuiHelpers.GlobalScale;
        return width switch
        {
            < 340f => ListZoomCompact,
            < 720f => 1f,
            _ => ListZoomLarge,
        };
    }

    public static int GetListColumns(float width, float gap, float zoom, float minCardWidth = 270f)
        => Math.Clamp((int)((width + gap) / (minCardWidth * zoom * ImGuiHelpers.GlobalScale + gap)), 1, 4);

    public static void DrawCardGrid<T>(IReadOnlyCollection<T> items, Action<T, Vector2, Vector2, float> drawCard,
        float minCardWidth = 270f, Func<T, float, float>? extraHeight = null)
    {
        if (items.Count == 0) return;
        float scale = ImGuiHelpers.GlobalScale;
        float gap = 8f * scale;
        float zoom = GetListZoom();
        float width = ImGui.GetContentRegionAvail().X;
        // La place de la barre de défilement est toujours réservée : sinon son apparition changerait le nombre de colonnes, en boucle.
        float stableWidth = ImGui.GetScrollMaxY() > 0f ? width : width - ImGui.GetStyle().ScrollbarSize;
        int columns = Math.Min(GetListColumns(stableWidth, gap, zoom, minCardWidth), items.Count);
        float cardWidth = (width - gap * (columns - 1)) / columns;
        float baseHeight = ListCardHeight * zoom * scale;
        var origin = ImGui.GetCursorScreenPos();
        float y = 0f;
        float rowHeight = baseHeight;
        int column = 0;
        foreach (var item in items)
        {
            if (column == columns)
            {
                y += rowHeight + gap;
                rowHeight = baseHeight;
                column = 0;
            }

            float height = baseHeight + (extraHeight?.Invoke(item, cardWidth) ?? 0f);
            rowHeight = MathF.Max(rowHeight, height);
            drawCard(item, origin + new Vector2(column * (cardWidth + gap), y), new Vector2(cardWidth, height), zoom);
            column++;
        }

        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(width, y + rowHeight));
    }

    public static void DrawListCardBackground(string id, Vector2 min, Vector2 max, Vector4? tint, bool dimmed = false)
    {
        float rounding = RadiusCard * ImGuiHelpers.GlobalScale;
        bool pointed = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && ImGui.IsMouseHoveringRect(min, max);
        ImGui.GetWindowDrawList().AddRectFilled(min, max, ImGui.GetColorU32(ThemeListCard), rounding);
        DrawCardTint(tint, min, max, rounding, ImDrawFlags.RoundCornersAll, dimmed, AnimateHover(id, pointed));
    }

    // Le texte entier s'affiche en infobulle s'il est coupé. La carte doit être le dernier élément ImGui posé.
    public static void DrawCardText(Vector2 position, float maxWidth, string text, Vector4 color)
    {
        var shown = TruncateToWidth(text, maxWidth);
        ImGui.GetWindowDrawList().AddText(position, ImGui.GetColorU32(color), shown);
        if (!string.Equals(shown, text, StringComparison.Ordinal)
            && ImGui.IsMouseHoveringRect(position, position + new Vector2(maxWidth, ImGui.GetTextLineHeight())))
            AttachToolTip(text);
    }

    public static float DrawCardTextRuns(Vector2 position, float maxWidth, IReadOnlyCollection<(string Text, Vector4 Color)> runs, bool tooltipWhenCut = false)
    {
        var drawList = ImGui.GetWindowDrawList();
        float x = 0f;
        foreach (var (text, color) in runs)
        {
            var shown = TruncateToWidth(text, maxWidth - x);
            drawList.AddText(position + new Vector2(x, 0f), ImGui.GetColorU32(color), shown);
            x += ImGui.CalcTextSize(shown).X;
            if (string.Equals(shown, text, StringComparison.Ordinal)) continue;
            if (tooltipWhenCut && ImGui.IsMouseHoveringRect(position, position + new Vector2(maxWidth, ImGui.GetTextLineHeight())))
                AttachToolTip(string.Concat(runs.Select(run => run.Text)));
            break;
        }
        return x;
    }

    public void DrawCardIcon(IDalamudTextureWrap? texture, Vector4 color, Vector2 min, float size, FontAwesomeIcon? glyph = null, string? initials = null)
    {
        var drawList = ImGui.GetWindowDrawList();
        var max = min + new Vector2(size);
        float rounding = size * 0.22f;
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(color with { W = 0.22f }), rounding);
        if (texture != null && texture.Handle != IntPtr.Zero)
        {
            drawList.AddImageRounded(texture.Handle, min, max, Vector2.Zero, Vector2.One, ImGui.GetColorU32(Vector4.One), rounding);
        }
        else
        {
            using var font = glyph != null ? ImRaii.PushFont(UiBuilder.IconFont) : UidFont.Push();
            var text = glyph?.ToIconString() ?? initials ?? string.Empty;
            float fontSize = size * 0.42f;
            var textSize = ImGui.CalcTextSize(text) * (fontSize / ImGui.GetFontSize());
            drawList.AddText(ImGui.GetFont(), fontSize, min + (new Vector2(size) - textSize) / 2f, ImGui.GetColorU32(color with { W = 1f }), text);
        }
        drawList.AddRect(min, max, ImGui.GetColorU32(color with { W = 0.65f }), rounding, ImDrawFlags.None, ImGuiHelpers.GlobalScale);
    }

    public static Vector2 PlainCardPadding => new Vector2(12f, 10f) * ImGuiHelpers.GlobalScale;

    public static float PlainCardRowWidth() => MathF.Max(1f, ImGui.GetContentRegionAvail().X - PlainCardPadding.X);

    public static void DrawPlainCard(string id, Action draw)
        => DrawCard(id, draw, PlainCardPadding, ThemeListCard, ThemeChildBg, stretchWidth: true);

    public static void DrawSectionHeading(FontAwesomeIcon icon, string title)
    {
        // Le dessin des icônes larges déborde de leur case : une marge évite qu'il soit coupé au bord de la liste.
        float iconBox = ImGui.GetFontSize() * 1.7f;
        var origin = ImGui.GetCursorScreenPos();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var glyph = icon.ToIconString();
            ImGui.GetWindowDrawList().AddText(origin + new Vector2((iconBox - ImGui.CalcTextSize(glyph).X) / 2f, 0f),
                ImGui.GetColorU32(AccentColor), glyph);
        }
        ImGui.SetCursorScreenPos(origin + new Vector2(iconBox + 6f * ImGuiHelpers.GlobalScale, 0f));
        ColorText(title.ToUpper(Loc.CurrentCulture), ThemeTextAccent);
        ImGuiHelpers.ScaledDummy(2f);
    }

    // Étirer la police par échelle de fenêtre la rend floue : chaque taille a sa propre police, dessinée
    // à l'échelle 1. L'échelle du parent, dont hérite une fenêtre enfant, est annulée au passage.
    public static IDisposable PushListZoom(float zoom)
    {
        IFontHandle? handle = null;
        if (zoom < 1f) handle = _listFontCompact;
        else if (zoom > 1f) handle = _listFontLarge;
        bool sharp = handle is { Available: true };

        float current = ImGui.GetFontSize();
        ImGui.SetWindowFontScale(1f);
        float own = current / ImGui.GetFontSize();
        var font = sharp ? handle!.Push() : null;
        var imFont = ImGui.GetFont();
        float inherited = ImGui.GetFontSize() / (imFont.FontSize * imFont.Scale * ImGui.GetIO().FontGlobalScale);
        ImGui.SetWindowFontScale((sharp ? 1f : zoom) / inherited);
        _listZoomDepth++;
        return new ListZoomScope(font, own);
    }

    // Les menus et les infobulles ouverts depuis une liste gardent la taille normale.
    public static IDisposable PushPopupFont()
        => ImRaii.PushFont(UiBuilder.DefaultFont, _listZoomDepth > 0);

    private static void LeaveListZoom() => _listZoomDepth--;

    private sealed class ListZoomScope(IDisposable? font, float previousScale) : IDisposable
    {
        public void Dispose()
        {
            LeaveListZoom();
            font?.Dispose();
            ImGui.SetWindowFontScale(previousScale);
        }
    }

    // Avancement du survol, de 0 à 1 : apparition en 120 ms, disparition en 200 ms, interruptible à tout moment.
    public static float AnimateHover(string id, bool hovered)
    {
        const float fadeInSeconds = 0.12f;
        const float fadeOutSeconds = 0.2f;
        uint key = ImGui.GetID(id);
        var storage = ImGui.GetStateStorage();
        float progress = storage.GetFloat(key, 0f);
        float delta = ImGui.GetIO().DeltaTime;
        float next = Math.Clamp(progress + (hovered ? delta / fadeInSeconds : -delta / fadeOutSeconds), 0f, 1f);
        if (MathF.Abs(next - progress) > float.Epsilon) storage.SetFloat(key, next);
        return next * next * (3f - 2f * next);
    }

    public static void DrawCardTint(Vector4? tint, Vector2 min, Vector2 max, float rounding, ImDrawFlags corners, bool dimmed, float hover)
    {
        const float minBrightness = 0.55f;
        var drawList = ImGui.GetWindowDrawList();
        var color = tint ?? Vector4.Zero;
        float brightness = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        if (brightness <= 0.01f)
        {
            if (hover > 0f) drawList.AddRectFilled(min, max, ImGui.GetColorU32(ThemeFrameBgHovered with { W = 0.45f * hover }), rounding, corners);
            return;
        }
        if (brightness < minBrightness) color *= minBrightness / brightness;

        float hoverOpacity = dimmed ? 0.16f : 0.3f;
        if (hover >= 1f)
        {
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(color with { W = hoverOpacity }), rounding, corners);
            return;
        }

        uint left = ImGui.GetColorU32(color with { W = float.Lerp(dimmed ? 0.08f : 0.22f, hoverOpacity, hover) });
        uint right = ImGui.GetColorU32(color with { W = hoverOpacity * hover });
        var (leftCorners, rightCorners) = corners switch
        {
            ImDrawFlags.RoundCornersAll => (ImDrawFlags.RoundCornersLeft, ImDrawFlags.RoundCornersRight),
            ImDrawFlags.RoundCornersTop => (ImDrawFlags.RoundCornersTopLeft, ImDrawFlags.RoundCornersTopRight),
            ImDrawFlags.RoundCornersBottom => (ImDrawFlags.RoundCornersBottomLeft, ImDrawFlags.RoundCornersBottomRight),
            _ => (ImDrawFlags.RoundCornersNone, ImDrawFlags.RoundCornersNone),
        };

        // Un dégradé ne sait pas arrondir ses coins : des bandes unies arrondies l'encadrent.
        float leftEnd = MathF.Round(min.X + rounding + 2f * ImGuiHelpers.GlobalScale);
        float rightStart = MathF.Round(min.X + (max.X - min.X) * 0.6f);
        drawList.AddRectFilled(min, max with { X = leftEnd }, left, rounding, leftCorners);
        drawList.AddRectFilledMultiColor(min with { X = leftEnd }, max with { X = rightStart }, left, right, right, left);
        if (hover > 0f) drawList.AddRectFilled(min with { X = rightStart }, max, right, rounding, rightCorners);
    }

    public static void SetFontScale(float scale)
    {
        ImGui.SetWindowFontScale(scale);
        _currentWindowFontScale = scale;
    }

    public static void DrawGrouped(Action imguiDrawAction, float? rounding = null, float? expectedWidth = null, bool drawBorder = true)
    {
        var cursorPos = ImGui.GetCursorPos();
        using (ImRaii.Group())
        {
            if (expectedWidth != null)
            {
                ImGui.Dummy(new(expectedWidth.Value, 0));
                ImGui.SetCursorPos(cursorPos);
            }

            imguiDrawAction.Invoke();
        }

        if (drawBorder)
        {
            ImGui.GetWindowDrawList().AddRect(
                ImGui.GetItemRectMin() - ImGui.GetStyle().ItemInnerSpacing,
                ImGui.GetItemRectMax() + ImGui.GetStyle().ItemInnerSpacing,
                ImGui.GetColorU32(ThemeCardBorder), rounding ?? RadiusCard * ImGuiHelpers.GlobalScale);
        }
    }

    public static void DrawCard(string id, Action draw, Vector2? padding = null, Vector4? background = null,
        Vector4? border = null, float? rounding = null, bool stretchWidth = false,
        Action<Vector2, Vector2, float, Vector4>? backgroundOverlay = null)
    {
        var style = ImGui.GetStyle();
        var padBase = style.FramePadding;
        var pad = padding ?? new Vector2(
            padBase.X + 4f * ImGuiHelpers.GlobalScale,
            padBase.Y + 3f * ImGuiHelpers.GlobalScale);
        var cardBg = background ?? ThemeCardBg;
        var cardBorder = border ?? ThemeCardBorder;
        float cardRounding = rounding ?? RadiusCard * ImGuiHelpers.GlobalScale;
        float borderThickness = Math.Max(1f, Math.Max(style.FrameBorderSize, 1f) * ImGuiHelpers.GlobalScale);
        float borderInset = borderThickness;

        var originalCursor = ImGui.GetCursorPos();
        if (stretchWidth)
        {
            ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMin().X);
        }

        var startCursor = ImGui.GetCursorPos();
        var drawList = ImGui.GetWindowDrawList();
        bool nested = IsInsideSectionCard(drawList);
        if (!nested)
        {
            drawList.ChannelsSplit(2);
            drawList.ChannelsSetCurrent(1);
        }

        ImGui.PushID(id);
        ImGui.SetCursorPos(new Vector2(startCursor.X + pad.X, startCursor.Y + pad.Y));
        ImGui.BeginGroup();
        draw();
        ImGui.EndGroup();
        ImGui.PopID();

        var contentMin = ImGui.GetItemRectMin();
        var contentMax = ImGui.GetItemRectMax();
        var cardMin = contentMin - pad;
        var cardMax = contentMax + pad;
        var outerMin = cardMin;
        var outerMax = cardMax;

        if (stretchWidth)
        {
            var windowPos = ImGui.GetWindowPos();
            var regionMin = ImGui.GetWindowContentRegionMin();
            var regionMax = ImGui.GetWindowContentRegionMax();
            var scrollX = ImGui.GetScrollX();
            cardMin.X = windowPos.X + regionMin.X + scrollX;
            cardMax.X = windowPos.X + regionMax.X + scrollX;
            outerMin.X = cardMin.X;
            outerMax.X = cardMax.X;
            startCursor.X = ImGui.GetWindowContentRegionMin().X;
        }

        var drawMin = new Vector2(cardMin.X + borderInset, cardMin.Y + borderInset);
        var drawMax = new Vector2(cardMax.X - borderInset, cardMax.Y - borderInset);
        var clipMin = drawList.GetClipRectMin();
        var clipMax = drawList.GetClipRectMax();
        var clipInset = new Vector2(borderThickness * 0.5f + 0.5f, borderThickness * 0.5f + 0.5f);
        drawMin = Vector2.Max(drawMin, clipMin + clipInset);
        drawMax = Vector2.Min(drawMax, clipMax - clipInset);
        if (drawMax.X <= drawMin.X)
        {
            drawMax.X = drawMin.X + borderThickness;
        }
        if (drawMax.Y <= drawMin.Y)
        {
            drawMax.Y = drawMin.Y + borderThickness;
        }

        drawList.ChannelsSetCurrent(nested ? 1 : 0);
        drawList.AddRectFilled(drawMin, drawMax, ImGui.ColorConvertFloat4ToU32(cardBg), cardRounding);
        if (cardBorder.W > 0f && borderThickness > 0f)
        {
            drawList.AddRect(drawMin, drawMax, ImGui.ColorConvertFloat4ToU32(cardBorder), cardRounding, ImDrawFlags.None, borderThickness);
        }
        // Posé sur le fond mais sous le contenu : même canal que le fond, soumis après lui.
        backgroundOverlay?.Invoke(
            drawMin + new Vector2(borderThickness), drawMax - new Vector2(borderThickness),
            MathF.Max(cardRounding - borderThickness, 0f), cardBg);
        if (nested)
            drawList.ChannelsSetCurrent(2);
        else
            drawList.ChannelsMerge();

        ImGui.SetCursorPos(startCursor);
        var dummyWidth = outerMax.X - outerMin.X;
        var dummyHeight = outerMax.Y - outerMin.Y;
        ImGui.Dummy(new Vector2(dummyWidth, dummyHeight));
        ImGui.SetCursorPos(new Vector2(startCursor.X, startCursor.Y + dummyHeight));

        if (!stretchWidth)
        {
            ImGui.SetCursorPosX(originalCursor.X);
        }
        else
        {
            ImGui.SetCursorPosX(startCursor.X);
        }
    }

    // Encadré d'information : icône, texte, fond teinté de la couleur du message.
    /// <summary>
    /// État vide d'une page : icône atténuée, titre, courte explication et, si besoin, une action.
    /// </summary>
    /// <returns>Vrai quand le bouton d'action est cliqué.</returns>
    public bool DrawEmptyState(FontAwesomeIcon icon, string title, string hint, string? buttonLabel = null,
        FontAwesomeIcon? buttonIcon = null, float? topPadding = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var avail = ImGui.GetContentRegionAvail();
        var wrapWidth = MathF.Min(avail.X * 0.85f, 420f * scale);
        var accentDim = AccentColor with { W = 0.55f };

        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (topPadding ?? MathF.Max(8f * scale, avail.Y * 0.22f)));

        // Icône
        var iconText = icon.ToIconString();
        Vector2 iconSize;
        using (LargeIconFont.Push())
        {
            iconSize = ImGui.CalcTextSize(iconText);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (avail.X - iconSize.X) / 2f);
            ImGui.TextColored(accentDim, iconText);
        }

        ImGuiHelpers.ScaledDummy(8f);

        // Titre
        using (UidFont.Push())
        {
            var titleSize = ImGui.CalcTextSize(title);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (avail.X - titleSize.X) / 2f));
            ImGui.TextUnformatted(title);
        }

        ImGuiHelpers.ScaledDummy(2f);

        // Explication : chaque ligne est centrée, y compris quand le texte passe à la ligne.
        foreach (var line in WrapText(hint, wrapWidth))
        {
            var lineSize = ImGui.CalcTextSize(line);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (avail.X - lineSize.X) / 2f));
            ImGui.TextColored(ImGuiColors.DalamudGrey3, line);
        }

        if (string.IsNullOrEmpty(buttonLabel)) return false;

        ImGuiHelpers.ScaledDummy(12f);
        return DrawCallToActionButton(buttonLabel, buttonIcon, avail.X);
    }

    // Bouton d'action principale en pilule, centré dans la largeur donnée.
    private static bool DrawCallToActionButton(string label, FontAwesomeIcon? icon, float availWidth)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 18f * scale;
        var gap = 8f * scale;
        var height = ImGui.GetFrameHeight() + 10f * scale;

        var iconText = icon?.ToIconString();
        var iconSize = Vector2.Zero;
        if (iconText != null)
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
                iconSize = ImGui.CalcTextSize(iconText);
        }
        var labelSize = ImGui.CalcTextSize(label);
        var contentWidth = labelSize.X + (iconText != null ? iconSize.X + gap : 0f);
        var size = new Vector2(contentWidth + padX * 2f, height);

        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (availWidth - size.X) / 2f));
        var min = ImGui.GetCursorScreenPos();
        var max = min + size;
        bool clicked = ImGui.InvisibleButton("##emptyStateAction", size);
        bool hovered = ImGui.IsItemHovered();
        bool active = ImGui.IsItemActive();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var dl = ImGui.GetWindowDrawList();
        var rounding = height / 2f;
        if (hovered)
        {
            var glow = 3f * scale;
            dl.AddRectFilled(min - new Vector2(glow), max + new Vector2(glow),
                ImGui.GetColorU32(AccentColor with { W = 0.22f }), rounding + glow);
        }
        var fill = active ? ThemeSliderGrabActive : AccentColor with { W = hovered ? 1f : 0.85f };
        dl.AddRectFilled(min, max, ImGui.GetColorU32(fill), rounding);
        dl.AddRect(min, max, ImGui.GetColorU32(ThemeSliderGrabActive with { W = hovered ? 0.9f : 0.5f }),
            rounding, ImDrawFlags.None, scale);

        var textColor = ImGui.GetColorU32(ThemeNavTextActive);
        var x = min.X + (size.X - contentWidth) / 2f;
        if (iconText != null)
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
                dl.AddText(new Vector2(x, min.Y + (height - iconSize.Y) / 2f), textColor, iconText);
            x += iconSize.X + gap;
        }
        dl.AddText(new Vector2(x, min.Y + (height - labelSize.Y) / 2f), textColor, label);

        return clicked;
    }

    private static List<string> WrapText(string text, float maxWidth)
    {
        var lines = new List<string>();
        var current = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (current.Length > 0 && ImGui.CalcTextSize(candidate).X > maxWidth)
            {
                lines.Add(current.ToString());
                current.Clear().Append(word);
            }
            else
            {
                current.Clear().Append(candidate);
            }
        }

        if (current.Length > 0) lines.Add(current.ToString());
        return lines;
    }

    public static void DrawNotice(string text, Vector4 color, FontAwesomeIcon icon = FontAwesomeIcon.ExclamationTriangle, Action? drawActions = null)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float availWidth = ImGui.GetContentRegionAvail().X;
        float padding = 8f * scale;
        var start = ImGui.GetCursorScreenPos();
        float startX = ImGui.GetCursorPosX();

        var drawList = ImGui.GetWindowDrawList();
        bool nested = IsInsideSectionCard(drawList);
        if (!nested)
        {
            drawList.ChannelsSplit(2);
            drawList.ChannelsSetCurrent(1);
        }

        ImGuiHelpers.ScaledDummy(4f);
        ImGui.Indent(padding);
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextColored(color, icon.ToIconString());
        ImGui.SameLine();
        ImGui.PushTextWrapPos(startX + availWidth - padding);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        if (drawActions != null)
        {
            ImGuiHelpers.ScaledDummy(2f);
            drawActions();
        }
        ImGui.Unindent(padding);
        ImGuiHelpers.ScaledDummy(4f);

        var max = new Vector2(start.X + availWidth, ImGui.GetCursorScreenPos().Y);
        float rounding = RadiusCard * scale;
        drawList.ChannelsSetCurrent(nested ? 1 : 0);
        drawList.AddRectFilled(start, max, ImGui.GetColorU32(WithAlpha(color, 0.10f)), rounding);
        drawList.AddRect(start, max, ImGui.GetColorU32(WithAlpha(color, 0.55f)), rounding);
        if (nested)
            drawList.ChannelsSetCurrent(2);
        else
            drawList.ChannelsMerge();
    }

    // En-tête repliable « › ● TITRE  N » : toute la ligne bascule l'état, le compteur va dans une
    // pastille de la couleur de la section. Renvoie vrai si la ligne est survolée.
    public static bool DrawCollapsibleHeader(string id, string title, string? count, Vector4 color, ref bool expanded,
        float width, float? height = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        float rowHeight = height ?? ImGui.GetTextLineHeight() + 6f * scale;
        width = MathF.Max(40f * scale, width);
        var min = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton(id, new Vector2(width, rowHeight)))
            expanded = !expanded;
        bool hovered = ImGui.IsItemHovered();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var dl = ImGui.GetWindowDrawList();
        if (hovered)
            dl.AddRectFilled(min, min + new Vector2(width, rowHeight), ImGui.GetColorU32(color with { W = 0.08f }), RadiusControl * scale);

        float textY = min.Y + (rowHeight - ImGui.GetTextLineHeight()) / 2f;
        float x = min.X + 4f * scale;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var chevron = (expanded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight).ToIconString();
            var chevronSize = ImGui.CalcTextSize(chevron);
            dl.AddText(new Vector2(x + (10f * scale - chevronSize.X) / 2f, min.Y + (rowHeight - chevronSize.Y) / 2f),
                ImGui.GetColorU32(ImGuiColors.DalamudGrey), chevron);
        }
        x += 16f * scale;
        dl.AddCircleFilled(new Vector2(x + 3f * scale, min.Y + rowHeight / 2f), 3.5f * scale, ImGui.GetColorU32(color));
        x += 12f * scale;
        var upper = title.ToUpper(Loc.CurrentCulture);
        dl.AddText(new Vector2(x, textY), ImGui.GetColorU32(color), upper);
        x += ImGui.CalcTextSize(upper).X + 7f * scale;

        if (!string.IsNullOrEmpty(count))
        {
            var pad = new Vector2(6f, 0f) * scale;
            var size = ImGui.CalcTextSize(count) + pad * 2f;
            var pillMin = new Vector2(x, textY + (ImGui.GetTextLineHeight() - size.Y) / 2f);
            dl.AddRectFilled(pillMin, pillMin + size, ImGui.GetColorU32(color with { W = 0.18f }), size.Y / 2f);
            dl.AddText(pillMin + pad, ImGui.GetColorU32(color), count);
        }

        return hovered;
    }

    // trailing : résumé gris calé à droite sur la ligne du titre (compteur, taille…), avec son infobulle.
    public static void DrawCardTitle(FontAwesomeIcon icon, string title, Vector4? accent = null,
        string? trailing = null, string? trailingTooltip = null)
    {
        var color = accent ?? AccentColor;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextColored(color, icon.ToIconString());
        ImGui.SameLine();
        ImGui.TextColored(color, title);
        if (!string.IsNullOrEmpty(trailing))
        {
            float trailingWidth = ImGui.CalcTextSize(trailing).X;
            ImGui.SameLine();
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - trailingWidth));
            ImGui.TextColored(ImGuiColors.DalamudGrey, trailing);
            if (!string.IsNullOrEmpty(trailingTooltip))
                AttachToolTip(trailingTooltip);
        }
        ImGuiHelpers.ScaledDummy(2f);
    }

    private static (Vector2 Start, float Width, float Padding, ImDrawListPtr DrawList, int Frame)? _openSectionCard;

    // Carte de section pleine largeur : titre et icône en accent, fond posé derrière le contenu.
    // Ouvrir une section ferme la précédente, ce qui laisse le code appelant à plat et rend
    // un return anticipé inoffensif. La dernière se ferme avec EndSectionCard.
    // Une section s'ouvre et se ferme dans la même fenêtre : la fermer avant d'entrer dans un Child.
    // Canaux : 0 fond de section, 1 fond d'une DrawCard posée dedans, 2 contenu.
    public static void BeginSectionCard(string title, FontAwesomeIcon icon, string? trailing = null, string? trailingTooltip = null)
    {
        EndSectionCard();

        float availWidth = ImGui.GetContentRegionAvail().X;
        float padding = 8f * ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        _openSectionCard = (ImGui.GetCursorScreenPos(), availWidth, padding, drawList, ImGui.GetFrameCount());

        drawList.ChannelsSplit(3);
        drawList.ChannelsSetCurrent(2);

        ImGuiHelpers.ScaledDummy(4f);
        ImGui.Indent(padding);
        ShiftContentRight(-padding);
        DrawCardTitle(icon, title, trailing: trailing, trailingTooltip: trailingTooltip);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + availWidth - padding * 2f);
    }

    // Marge droite de la carte : ImGui n'a pas d'équivalent d'Indent pour ce bord. On rétrécit
    // la zone de contenu de la fenêtre le temps de la section, pour que tableaux, curseurs et
    // textes qui se calent sur la largeur disponible s'arrêtent avant le contour.
    internal static unsafe void ShiftContentRight(float delta)
    {
        var window = ImGuiP.GetCurrentWindow().Handle;
        if (window == null) return;
        window->WorkRect.Max.X += delta;
        window->ContentRegionRect.Max.X += delta;
    }

    public static void EndSectionCard()
    {
        if (_openSectionCard is not { } card) return;
        _openSectionCard = null;

        // Une section restée ouverte à l'image précédente : sa pile a déjà été remise à zéro.
        if (card.Frame != ImGui.GetFrameCount()) return;

        // Fermée depuis une autre fenêtre : le curseur courant ne décrit plus la carte. On rend
        // les canaux sans dessiner de fond plutôt que de poser un rectangle au mauvais endroit.
        if (!SameDrawList(card.DrawList, ImGui.GetWindowDrawList()))
        {
            card.DrawList.ChannelsMerge();
            return;
        }

        ImGui.PopTextWrapPos();
        ShiftContentRight(card.Padding);
        ImGui.Unindent(card.Padding);
        ImGuiHelpers.ScaledDummy(4f);

        float rounding = RadiusCard * ImGuiHelpers.GlobalScale;
        var min = card.Start;
        var max = new Vector2(card.Start.X + card.Width, ImGui.GetCursorScreenPos().Y);
        card.DrawList.ChannelsSetCurrent(0);
        card.DrawList.AddRectFilled(min, max, ImGui.GetColorU32(ThemeCardBg), rounding);
        card.DrawList.AddRect(min, max, ImGui.GetColorU32(ThemeCardBorder), rounding);
        card.DrawList.ChannelsMerge();

        ImGuiHelpers.ScaledDummy(6f);
    }

    private static unsafe bool SameDrawList(ImDrawListPtr a, ImDrawListPtr b) => a.Handle == b.Handle;

    private static bool IsInsideSectionCard(ImDrawListPtr drawList)
        => _openSectionCard is { } card && card.Frame == ImGui.GetFrameCount() && SameDrawList(card.DrawList, drawList);

    public static void DrawSectionCard(string title, FontAwesomeIcon icon, Action draw)
    {
        BeginSectionCard(title, icon);
        draw();
        EndSectionCard();
    }

    public static bool DrawArrowToggle(ref bool state, string id)
    {
        var framePadding = ImGui.GetStyle().FramePadding;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(framePadding.X, framePadding.Y * 0.85f));
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.08f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.16f));
        bool clicked = ImGui.ArrowButton(id, state ? ImGuiDir.Down : ImGuiDir.Right);
        ImGui.PopStyleColor(3);
        ImGui.PopStyleVar();
        if (clicked)
        {
            state = !state;
        }
        return state;
    }

    public static float GetCardContentPaddingX()
    {
        var style = ImGui.GetStyle();
        return style.FramePadding.X + 4f * ImGuiHelpers.GlobalScale;
    }

    public static void DrawGroupedCenteredColorText(string text, Vector4 color, float? maxWidth = null)
    {
        var availWidth = ImGui.GetContentRegionAvail().X;
        var textWidth = ImGui.CalcTextSize(text, hideTextAfterDoubleHash: false, availWidth).X;
        if (maxWidth != null && textWidth > maxWidth * ImGuiHelpers.GlobalScale) textWidth = maxWidth.Value * ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth / 2f) - (textWidth / 2f));
        DrawGrouped(() =>
        {
            ColorTextWrapped(text, color, ImGui.GetCursorPosX() + textWidth);
        }, expectedWidth: maxWidth == null ? null : maxWidth * ImGuiHelpers.GlobalScale);
    }

    public static void DrawOutlinedFont(string text, Vector4 fontColor, Vector4 outlineColor, int thickness)
    {
        var original = ImGui.GetCursorPos();

        using (ImRaii.PushColor(ImGuiCol.Text, outlineColor))
        {
            ImGui.SetCursorPos(original with { Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness, Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness, Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness, Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness, Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
        }

        using (ImRaii.PushColor(ImGuiCol.Text, fontColor))
        {
            ImGui.SetCursorPos(original);
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original);
            ImGui.TextUnformatted(text);
        }
    }

    public static void DrawOutlinedFont(ImDrawListPtr drawList, string text, Vector2 textPos, uint fontColor, uint outlineColor, int thickness)
    {
        drawList.AddText(textPos with { Y = textPos.Y - thickness },
            outlineColor, text);
        drawList.AddText(textPos with { X = textPos.X - thickness },
            outlineColor, text);
        drawList.AddText(textPos with { Y = textPos.Y + thickness },
            outlineColor, text);
        drawList.AddText(textPos with { X = textPos.X + thickness },
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X - thickness, textPos.Y - thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X + thickness, textPos.Y + thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X - thickness, textPos.Y + thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X + thickness, textPos.Y - thickness),
            outlineColor, text);

        drawList.AddText(textPos, fontColor, text);
        drawList.AddText(textPos, fontColor, text);
    }

    public static void DrawTree(string leafName, Action drawOnOpened, ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.None)
    {
        using var tree = ImRaii.TreeNode(leafName, flags);
        if (tree)
        {
            drawOnOpened();
        }
    }

    /// <summary>État neutre : présent / absent, en ligne / hors ligne. Ni l'un ni l'autre n'est un problème.</summary>
    public static Vector4 GetBoolColor(bool input) => input ? AccentColor : ImGuiColors.DalamudGrey;

    /// <summary>Réussite ou échec : le faux mérite l'attention (envoi raté, plugin manquant, action impossible).</summary>
    public static Vector4 GetSuccessColor(bool input) => input ? AccentColor : ImGuiColors.DalamudRed;

    public float GetIconTextButtonSize(FontAwesomeIcon icon, string text)
    {
        Vector2 vector;
        using (IconFont.Push())
            vector = ImGui.CalcTextSize(icon.ToIconString());

        Vector2 vector2 = ImGui.CalcTextSize(text);
        float num = 3f * ImGuiHelpers.GlobalScale;
        return vector.X + vector2.X + ImGui.GetStyle().FramePadding.X * 2f + num;
    }

    public static Vector2 GetIconSize(FontAwesomeIcon icon)
    {
        using var font = ImRaii.PushFont(UiBuilder.IconFont);
        var iconSize = ImGui.CalcTextSize(icon.ToIconString());
        return iconSize;
    }

    public static string GetNotes(List<Pair> pairs)
    {
        StringBuilder sb = new();
        sb.AppendLine(_notesStart);
        foreach (var entry in pairs)
        {
            var note = entry.GetNote();
            if (note.IsNullOrEmpty()) continue;

            sb.Append(entry.UserData.UID).Append(":\"").Append(entry.GetNote()).AppendLine("\"");
        }
        sb.AppendLine(_notesEnd);

        return sb.ToString();
    }

    public static float GetWindowContentRegionWidth()
    {
        return ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
    }

    public static float GetWindowContentRegionHeight()
    {
        return ImGui.GetWindowContentRegionMax().Y - ImGui.GetWindowContentRegionMin().Y;
    }

    public static void ShowHandOnHover()
    {
        if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
    }

    public bool IconButton(FontAwesomeIcon icon, float? height = null)
    {
        string text = icon.ToIconString();

        ImGui.PushID(text);
        Vector2 vector;
        using (IconFont.Push())
            vector = ImGui.CalcTextSize(text);
        ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
        Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
        float x = vector.X + ImGui.GetStyle().FramePadding.X * 2f;
        float frameHeight = height ?? ImGui.GetFrameHeight();
        using var hoverColor = ImRaii.PushColor(ImGuiCol.ButtonHovered, AccentHoverColor);
        using var activeColor = ImRaii.PushColor(ImGuiCol.ButtonActive, AccentActiveColor);
        bool result = ImGui.Button(string.Empty, new Vector2(x, frameHeight));
        ShowHandOnHover();
        Vector2 pos = new Vector2(cursorScreenPos.X + ImGui.GetStyle().FramePadding.X,
            cursorScreenPos.Y + (height ?? ImGui.GetFrameHeight()) / 2f - (vector.Y / 2f));
        using (IconFont.Push())
            windowDrawList.AddText(pos, ImGui.GetColorU32(ImGuiCol.Text), text);
        ImGui.PopID();

        return result;
    }

    public bool IconButtonCentered(FontAwesomeIcon icon, float? height = null, float xOffset = 0f, float yOffset = 0f, bool square = false, Vector4? hoverFill = null)
    {
        string text = icon.ToIconString();

        ImGui.PushID($"centered-{text}");
        Vector2 glyphSize;
        using (IconFont.Push())
            glyphSize = ImGui.CalcTextSize(text);
        float frameHeight = height ?? ImGui.GetFrameHeight();
        float buttonWidth = square ? frameHeight : glyphSize.X + ImGui.GetStyle().FramePadding.X * 2f;
        using var hoverColor = ImRaii.PushColor(ImGuiCol.ButtonHovered, hoverFill ?? AccentHoverColor);
        using var activeColor = ImRaii.PushColor(ImGuiCol.ButtonActive, hoverFill ?? AccentActiveColor);
        bool clicked = ImGui.Button(string.Empty, new Vector2(buttonWidth, frameHeight));
        ShowHandOnHover();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var center = (min + max) / 2f;
        Vector2 pos = new Vector2(
            center.X - glyphSize.X / 2f + xOffset,
            center.Y - glyphSize.Y / 2f + yOffset);
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        using (IconFont.Push())
            drawList.AddText(pos, ImGui.GetColorU32(ImGuiCol.Text), text);
        ImGui.PopID();

        return clicked;
    }
    public bool IconPauseButtonCentered(float? height = null, Vector4? hoverFill = null)
    {
        ImGui.PushID("centered-pause-custom");
        Vector2 glyphSize;
        using (IconFont.Push())
            glyphSize = ImGui.CalcTextSize(FontAwesomeIcon.Pause.ToIconString());
        float frameHeight = height ?? ImGui.GetFrameHeight();
        float buttonWidth = glyphSize.X + ImGui.GetStyle().FramePadding.X * 2f;

        using var hoverColor = ImRaii.PushColor(ImGuiCol.ButtonHovered, hoverFill ?? AccentHoverColor);
        using var activeColor = ImRaii.PushColor(ImGuiCol.ButtonActive, hoverFill ?? AccentActiveColor);

        var drawList = ImGui.GetWindowDrawList();
        var buttonTopLeft = ImGui.GetCursorScreenPos();
        bool clicked = ImGui.Button(string.Empty, new Vector2(buttonWidth, frameHeight));
        ShowHandOnHover();

        var textColor = ImGui.GetColorU32(ImGuiCol.Text);

        float h = frameHeight * 0.55f;                   // bar height
        float w = MathF.Max(1f, frameHeight * 0.16f);    // bar width
        float gap = MathF.Max(1f, w * 0.9f);             // gap between bars
        float total = 2f * w + gap;

        float startX = buttonTopLeft.X + (buttonWidth - total) / 2f;
        float startY = buttonTopLeft.Y + (frameHeight - h) / 2f;
        float rounding = w * 0.35f;

        drawList.AddRectFilled(new Vector2(startX, startY), new Vector2(startX + w, startY + h), textColor, rounding);
        float rightX = startX + w + gap;
        drawList.AddRectFilled(new Vector2(rightX, startY), new Vector2(rightX + w, startY + h), textColor, rounding);

        ImGui.PopID();
        return clicked;
    }

    public bool IconPlusButtonCentered(float? height = null)
    {
        ImGui.PushID("centered-plus-custom");
        Vector2 glyphSize;
        using (IconFont.Push())
            glyphSize = ImGui.CalcTextSize(FontAwesomeIcon.Plus.ToIconString());
        float frameHeight = height ?? ImGui.GetFrameHeight();
        float buttonWidth = glyphSize.X + ImGui.GetStyle().FramePadding.X * 2f;

        using var hoverColor = ImRaii.PushColor(ImGuiCol.ButtonHovered, AccentHoverColor);
        using var activeColor = ImRaii.PushColor(ImGuiCol.ButtonActive, AccentActiveColor);

        var drawList = ImGui.GetWindowDrawList();
        var buttonTopLeft = ImGui.GetCursorScreenPos();
        bool clicked = ImGui.Button(string.Empty, new Vector2(buttonWidth, frameHeight));
        ShowHandOnHover();

        var color = ImGui.GetColorU32(ImGuiCol.Text);

        float armThickness = MathF.Max(1f, frameHeight * 0.14f);
        float crossSize = frameHeight * 0.55f; // total length of vertical/horizontal arms
        float startX = buttonTopLeft.X + (buttonWidth - crossSize) / 2f;
        float startY = buttonTopLeft.Y + (frameHeight - crossSize) / 2f;
        float endX = startX + crossSize;
        float endY = startY + crossSize;
        float r = armThickness * 0.35f;

        float hY1 = startY + (crossSize - armThickness) / 2f;
        drawList.AddRectFilled(new Vector2(startX, hY1), new Vector2(endX, hY1 + armThickness), color, r);
        float vX1 = startX + (crossSize - armThickness) / 2f;
        drawList.AddRectFilled(new Vector2(vX1, startY), new Vector2(vX1 + armThickness, endY), color, r);

        ImGui.PopID();
        return clicked;
    }

    private bool IconTextButtonInternal(FontAwesomeIcon icon, string text, Vector4? defaultColor = null, float? width = null, bool useAccentHover = true, float? height = null)
    {
        int colorsPushed = 0;
        if (defaultColor.HasValue)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, defaultColor.Value);
            colorsPushed++;
        }
        if (useAccentHover)
        {
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, AccentHoverColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, AccentActiveColor);
            colorsPushed += 2;
        }

        ImGui.PushID(text);
        Vector2 iconSize;
        using (IconFont.Push())
            iconSize = ImGui.CalcTextSize(icon.ToIconString());
        Vector2 textSize = ImGui.CalcTextSize(text);
        ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
        Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
        float spacing = 3f * ImGuiHelpers.GlobalScale;
        float totalContentWidth = iconSize.X + spacing + textSize.X;
        float x = width ?? totalContentWidth + ImGui.GetStyle().FramePadding.X * 2f;
        float h = height ?? ImGui.GetFrameHeight();

        bool result = ImGui.Button(string.Empty, new Vector2(x, h));
        ShowHandOnHover();

        float offsetX = (x - totalContentWidth) / 2f;
        float offsetY = (h - MathF.Max(iconSize.Y, textSize.Y)) / 2f;

        Vector2 iconPos = new Vector2(cursorScreenPos.X + offsetX, cursorScreenPos.Y + offsetY);
        using (IconFont.Push())
            windowDrawList.AddText(iconPos, ImGui.GetColorU32(ImGuiCol.Text), icon.ToIconString());

        Vector2 textPos = new Vector2(iconPos.X + iconSize.X + spacing, cursorScreenPos.Y + offsetY);
        windowDrawList.AddText(textPos, ImGui.GetColorU32(ImGuiCol.Text), text);

        ImGui.PopID();
        if (colorsPushed > 0)
        {
            ImGui.PopStyleColor(colorsPushed);
        }

        return result;
    }

    public bool IconTextButton(FontAwesomeIcon icon, string text, float? width = null, bool isInPopup = false, Vector4? buttonColor = null, float? height = null)
    {
        return IconTextButtonInternal(icon, text,
            buttonColor ?? (isInPopup ? ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.PopupBg)) : null),
            width <= 0 ? null : width,
            !isInPopup,
            height <= 0 ? null : height);
    }

    public static void SetScaledWindowSize(float width, bool centerWindow = true)
    {
        var newLineHeight = ImGui.GetCursorPosY();
        ImGui.NewLine();
        newLineHeight = ImGui.GetCursorPosY() - newLineHeight;
        var y = ImGui.GetCursorPos().Y + ImGui.GetWindowContentRegionMin().Y - newLineHeight * 2 - ImGui.GetStyle().ItemSpacing.Y;

        SetScaledWindowSize(width, y, centerWindow, scaledHeight: true);
    }

    public static void SetScaledWindowSize(float width, float height, bool centerWindow = true, bool scaledHeight = false)
    {
        ImGui.SameLine();
        var x = width * ImGuiHelpers.GlobalScale;
        var y = scaledHeight ? height : height * ImGuiHelpers.GlobalScale;

        if (centerWindow)
        {
            CenterWindow(x, y);
        }

        ImGui.SetWindowSize(new Vector2(x, y));
    }

    public static bool ShiftPressed() => (GetKeyState(0xA1) & 0x8000) != 0 || (GetKeyState(0xA0) & 0x8000) != 0;

    public static void TextWrapped(string text, float wrapPos = 0)
    {
        ImGui.PushTextWrapPos(wrapPos);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    public static Vector4 UploadColor((long, long) data)
    {
        if (data.Item1 == 0) return ImGuiColors.DalamudGrey;
        if (data.Item1 == data.Item2) return ImGuiColors.ParsedGreen;
        return ImGuiColors.DalamudYellow;
    }

    public bool ApplyNotesFromClipboard(string notes, bool overwrite)
    {
        var splitNotes = notes.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).ToList();
        var splitNotesStart = splitNotes.FirstOrDefault();
        var splitNotesEnd = splitNotes.LastOrDefault();
        if (!string.Equals(splitNotesStart, _notesStart, StringComparison.Ordinal) || !string.Equals(splitNotesEnd, _notesEnd, StringComparison.Ordinal))
        {
            return false;
        }

        splitNotes.RemoveAll(n => string.Equals(n, _notesStart, StringComparison.Ordinal) || string.Equals(n, _notesEnd, StringComparison.Ordinal));

        foreach (var note in splitNotes)
        {
            try
            {
                var splittedEntry = note.Split(":", 2, StringSplitOptions.RemoveEmptyEntries);
                var uid = splittedEntry[0];
                var comment = splittedEntry[1].Trim('"');
                if (_serverConfigurationManager.GetNoteForUid(uid) != null && !overwrite) continue;
                _serverConfigurationManager.SetNoteForUid(uid, comment);
            }
            catch
            {
                Logger.LogWarning("Could not parse {note}", note);
            }
        }

        _serverConfigurationManager.SaveNotes();

        return true;
    }

    public void BigText(string text, Vector4? color = null)
    {
        FontText(text, UidFont, color);
    }

    public void BooleanToColoredIcon(bool value, bool inline = true)
    {
        using var colorgreen = ImRaii.PushColor(ImGuiCol.Text, AccentColor, value);
        using var colorred = ImRaii.PushColor(ImGuiCol.Text, UiSharedService.AccentColor, !value);

        if (inline) ImGui.SameLine();

        if (value)
        {
            IconText(FontAwesomeIcon.Check);
        }
        else
        {
            IconText(FontAwesomeIcon.Times);
        }
    }

    public static string GetStorageFolderIssueText(StorageFolderIssue issue)
    {
        return issue switch
        {
            StorageFolderIssue.Missing => Loc.Get("Settings.Storage.Folder.Issue.Missing"),
            StorageFolderIssue.NotWritable => Loc.Get("Settings.Storage.Folder.Issue.NotWritable"),
            StorageFolderIssue.PenumbraDirectory => Loc.Get("Settings.Storage.Folder.Issue.Penumbra"),
            StorageFolderIssue.OneDrive => Loc.Get("Settings.Storage.Folder.Issue.OneDrive"),
            StorageFolderIssue.IllegalCharacters => Loc.Get("Settings.Storage.Folder.Issue.IllegalCharacters"),
            StorageFolderIssue.ForeignContent => Loc.Get("Settings.Storage.Folder.Issue.ForeignContent"),
            StorageFolderIssue.SameAsCurrent => Loc.Get("Settings.Storage.Folder.Issue.SameAsCurrent"),
            StorageFolderIssue.Nested => Loc.Get("Settings.Storage.Folder.Issue.Nested"),
            StorageFolderIssue.NotEnoughSpace => Loc.Get("Settings.Storage.Folder.Issue.NotEnoughSpace"),
            _ => string.Empty,
        };
    }

    public void DrawCacheDirectorySetting()
    {
        ColorTextWrapped(Loc.Get("Settings.Storage.Folder.Note"), ImGuiColors.DalamudYellow);
        var cacheDirectory = _configService.Current.CacheFolder;
        ImGui.SetNextItemWidth(MathF.Min(400 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        ImGui.InputText(Loc.Get("Settings.Storage.Folder.Label") + "##cache", ref cacheDirectory, 255, ImGuiInputTextFlags.ReadOnly);

        ImGui.SameLine();
        using (ImRaii.Disabled(_cacheMonitor.MareWatcher != null))
        {
            if (IconButton(FontAwesomeIcon.Folder))
            {
                FileDialogManager.OpenFolderDialog(Loc.Get("Settings.Storage.Folder.Pick"), (success, path) =>
                {
                    if (!success) return;

                    _cacheDirectoryIssue = StorageFolderValidator.Validate(path, _ipcManager.Penumbra.ModDirectory);

                    if (_cacheDirectoryIssue == StorageFolderIssue.None)
                    {
                        _configService.Current.CacheFolder = path;
                        _configService.Save();
                        _cacheMonitor.StartMareWatcher(path);
                        _cacheMonitor.InvokeScan();
                    }
                }, _dalamudUtil.IsWine ? @"Z:\" : @"C:\");
            }
        }
        if (_cacheMonitor.MareWatcher != null)
        {
            AttachToolTip(Loc.Get("Settings.Storage.Folder.MonitoringActive"));
        }

        if (_cacheDirectoryIssue != StorageFolderIssue.None)
        {
            ColorTextWrapped(GetStorageFolderIssueText(_cacheDirectoryIssue), UiSharedService.AccentColor);
        }

        float maxCacheSize = (float)_configService.Current.MaxLocalCacheInGiB;
        ImGui.SetNextItemWidth(MathF.Min(400 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 200 * ImGuiHelpers.GlobalScale));
        if (ThemedSlider.Float(Loc.Get("Settings.Storage.MaxSize") + "##maxStorageSize", ref maxCacheSize, 0f, 200f, "%.0f GiB", step: 5f))
        {
            // 0 n'a pas de sens pour un cache : le premier cran vaut 1 Gio.
            maxCacheSize = MathF.Max(1f, maxCacheSize);
            _configService.Current.MaxLocalCacheInGiB = maxCacheSize;
            _configService.Save();
        }
        DrawHelpText(Loc.Get("Settings.Storage.MaxSize.Help"));
    }

    private const int ComboColorCount = 8;
    private const int ComboStyleVarCount = 2;

    // Sélecteurs : flèche fondue dans le champ, liste détachée de la fenêtre (fond, bordure, marges)
    // et élément sélectionné mis en évidence. Reste poussé jusqu'à EndCombo pour styler la liste.
    private static void PushComboStyle()
    {
        ImGui.PushStyleColor(ImGuiCol.Button, ThemeFrameBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ThemeFrameBgHovered);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, ThemeFrameBgActive);
        ImGui.PushStyleColor(ImGuiCol.PopupBg, ThemePopupBg);
        ImGui.PushStyleColor(ImGuiCol.Border, ThemeBorder);
        ImGui.PushStyleColor(ImGuiCol.Header, ThemeSelectedBg);
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, ThemeFrameBgHovered);
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, ThemeFrameBgActive);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(ImGui.GetStyle().WindowPadding.X, 6f * ImGuiHelpers.GlobalScale));
        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
    }

    private static void PopComboStyle()
    {
        ImGui.PopStyleVar(ComboStyleVarCount);
        ImGui.PopStyleColor(ComboColorCount);
    }

    /// <summary>BeginCombo au style UmbraSync ; à fermer par <see cref="EndCombo"/> s'il renvoie vrai.</summary>
    public static bool BeginCombo(string label, string preview, ImGuiComboFlags flags = ImGuiComboFlags.None)
    {
        PushComboStyle();
        if (ImGui.BeginCombo(label, preview, flags)) return true;
        PopComboStyle();
        return false;
    }

    public static void EndCombo()
    {
        ImGui.EndCombo();
        PopComboStyle();
    }

    /// <summary>Équivalent stylé d'ImRaii.Combo.</summary>
    public static ThemedCombo Combo(string label, string preview, ImGuiComboFlags flags = ImGuiComboFlags.None)
        => new(label, preview, flags);

    /// <summary>Équivalent stylé d'ImGui.Combo sur une liste de libellés.</summary>
    public static bool Combo(string label, ref int currentItem, string[] items, int itemsCount)
    {
        PushComboStyle();
        try
        {
            return ImGui.Combo(label, ref currentItem, items, itemsCount);
        }
        finally
        {
            PopComboStyle();
        }
    }

    public sealed class ThemedCombo : IDisposable
    {
        private bool _disposed;

        internal ThemedCombo(string label, string preview, ImGuiComboFlags flags)
        {
            Success = BeginCombo(label, preview, flags);
        }

        public bool Success { get; }

        public static implicit operator bool(ThemedCombo combo) => combo.Success;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (Success) EndCombo();
        }
    }

    public T? DrawCombo<T>(string comboName, IEnumerable<T> comboItems, Func<T, string> toName,
        Action<T?>? onSelected = null, T? initialSelectedItem = default)
    {
        var comboItemList = comboItems as IList<T> ?? comboItems.ToList();
        if (comboItemList.Count == 0) return default;

        if (!_selectedComboItems.TryGetValue(comboName, out var selectedItem) && selectedItem == null)
        {
            if (!EqualityComparer<T>.Default.Equals(initialSelectedItem, default))
            {
                selectedItem = initialSelectedItem;
                _selectedComboItems[comboName] = selectedItem!;
                if (!EqualityComparer<T>.Default.Equals(initialSelectedItem, default))
                    onSelected?.Invoke(initialSelectedItem);
            }
            else
            {
                selectedItem = comboItemList[0];
                _selectedComboItems[comboName] = selectedItem!;
            }
        }

        if (UiSharedService.BeginCombo(comboName, toName((T)selectedItem!)))
        {
            foreach (var item in comboItemList)
            {
                bool isSelected = EqualityComparer<T>.Default.Equals(item, (T?)selectedItem);
                if (ImGui.Selectable(toName(item), isSelected))
                {
                    _selectedComboItems[comboName] = item!;
                    onSelected?.Invoke(item!);
                }
            }

            UiSharedService.EndCombo();
        }

        return (T)_selectedComboItems[comboName];
    }

    public T? DrawColorCombo<T>(string comboName, IEnumerable<T> comboItems, Func<T, (uint Color, string Name)> toEntry,
        Action<T?>? onSelected = null, T? initialSelectedItem = default)
    {
        var comboItemList = comboItems as IList<T> ?? comboItems.ToList();
        if (comboItemList.Count == 0) return default;

        if (!_selectedComboItems.TryGetValue(comboName, out var selectedItem) && selectedItem == null)
        {
            if (!EqualityComparer<T>.Default.Equals(initialSelectedItem, default))
            {
                selectedItem = initialSelectedItem;
                _selectedComboItems[comboName] = selectedItem!;
                if (!EqualityComparer<T>.Default.Equals(initialSelectedItem, default))
                    onSelected?.Invoke(initialSelectedItem);
            }
            else
            {
                selectedItem = comboItemList[0];
                _selectedComboItems[comboName] = selectedItem!;
            }
        }

        var entry = toEntry((T)selectedItem!);
        ImGui.PushStyleColor(ImGuiCol.Text, ColorHelpers.RgbaUintToVector4(ColorHelpers.SwapEndianness(entry.Color)));
        if (UiSharedService.BeginCombo(comboName, entry.Name))
        {
            foreach (var item in comboItemList)
            {
                entry = toEntry(item);
                ImGui.PushStyleColor(ImGuiCol.Text, ColorHelpers.RgbaUintToVector4(ColorHelpers.SwapEndianness(entry.Color)));
                bool isSelected = EqualityComparer<T>.Default.Equals(item, (T)selectedItem!);
                if (ImGui.Selectable(entry.Name, isSelected))
                {
                    _selectedComboItems[comboName] = item!;
                    onSelected?.Invoke(item!);
                }
                ImGui.PopStyleColor();
            }

            UiSharedService.EndCombo();
        }
        ImGui.PopStyleColor();

        return (T)_selectedComboItems[comboName];
    }

    public void DrawFileScanState()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.Get("Settings.Storage.Scanner.Title"));
        ImGui.SameLine();
        if (_cacheMonitor.IsScanRunning)
        {
            ImGui.AlignTextToFramePadding();

            ImGui.TextUnformatted(Loc.Get("Settings.Storage.Scanner.Running"));
            ImGui.TextUnformatted(Loc.Get("Settings.Storage.Scanner.Progress"));
            ImGui.SameLine();
            ImGui.TextUnformatted(_cacheMonitor.TotalFiles == 1
                ? Loc.Get("Settings.Storage.Scanner.Collecting")
                : Loc.Get("Settings.Storage.Scanner.Processing", _cacheMonitor.CurrentFileProgress, _cacheMonitor.TotalFilesStorage, _cacheMonitor.TotalFiles));
            AttachToolTip(Loc.Get("Settings.Storage.Scanner.Processing.Tooltip"));
        }
        else if (_cacheMonitor.HaltScanLocks.Any(f => f.Value.Value > 0))
        {
            ImGui.AlignTextToFramePadding();

            ImGui.TextUnformatted(Loc.Get("Settings.Storage.Scanner.Halted",
                string.Join(", ", _cacheMonitor.HaltScanLocks.Where(f => f.Value.Value > 0).Select(locker => locker.Key + ": " + locker.Value.Value))));
            ImGui.SameLine();
            if (ImGui.Button(Loc.Get("Settings.Storage.Scanner.ResetLocks") + "##clearlocks"))
            {
                _cacheMonitor.ResetLocks();
            }
        }
        else
        {
            ImGui.TextUnformatted(Loc.Get("Settings.Storage.Scanner.Idle"));
            if (_configService.Current.InitialScanComplete)
            {
                ImGui.SameLine();
                if (IconTextButton(FontAwesomeIcon.Play, Loc.Get("Settings.Storage.Scanner.ForceRescan")))
                {
                    _cacheMonitor.InvokeScan();
                }
            }
        }
    }
    public void DrawHelpText(string helpText)
    {
        ImGui.SameLine();
        IconText(FontAwesomeIcon.QuestionCircle, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        AttachToolTip(helpText);
    }

    public bool DrawOtherPluginState(bool intro = false)
    {
        var check = FontAwesomeIcon.Check;
        var cross = FontAwesomeIcon.SquareXmark;

        if (intro)
        {
            SetFontScale(0.8f);
            BigText(Loc.Get("Settings.Plugins.Mandatory"));
            SetFontScale(1.0f);

            DrawPluginEntry("Penumbra", _penumbraExists, check, cross);
            DrawPluginEntry("Glamourer", _glamourerExists, check, cross, _glamourerUnavailableReason);

            SetFontScale(0.8f);
            BigText(Loc.Get("Settings.Plugins.Optional"));
            SetFontScale(1.0f);
            UiSharedService.TextWrapped(Loc.Get("Settings.Plugins.Optional.Hint"));

            DrawPluginEntry("SimpleHeels", _heelsExists, check, cross);
            DrawPluginEntry("Customize+", _customizePlusExists, check, cross);
            DrawPluginEntry("Honorific", _honorificExists, check, cross);
            DrawPluginEntry("PetNicknames", _petNamesExists, check, cross);
            DrawPluginEntry("Moodles", _moodlesExists, check, cross);
            DrawPluginEntry("Brio", _brioExists, check, cross);
            DrawPluginEntry("Stagehand", _stagehandExists, check, cross, _stagehandUnavailableReason);
            DrawPluginEntry("A Quest Reborn", _questRebornExists, check, cross);
            DrawPluginEntry("Chat2", _chatTwoExists, check, cross);
            DrawPluginEntry("Chat Proximity", _chatProximityExists, check, cross);
        }
        else
        {
            // Mandatory plugins — single line
            ImGui.TextUnformatted(Loc.Get("Settings.Plugins.Mandatory"));
            ImGui.SameLine();
            DrawHelpText(Loc.Get("Settings.Plugins.Mandatory.Hint"));
            if (ImGui.BeginTable("##MandatoryPlugins", 2, ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("##col1", ImGuiTableColumnFlags.None, 130f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("##col2", ImGuiTableColumnFlags.None);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                DrawPluginEntry("Penumbra", _penumbraExists, check, cross);
                ImGui.TableNextColumn();
                DrawPluginEntry("Glamourer", _glamourerExists, check, cross, _glamourerUnavailableReason);
                ImGui.EndTable();
            }

            if (!_penumbraExists || !_glamourerExists)
            {
                ImGuiHelpers.ScaledDummy(2f);
                ColorTextWrapped(Loc.Get("Settings.Plugins.MissingMandatory"), AccentColor);
                if (!string.IsNullOrEmpty(_glamourerUnavailableReason))
                    ColorTextWrapped(_glamourerUnavailableReason, ImGuiColors.DalamudYellow);
            }

            ImGuiHelpers.ScaledDummy(4f);

            // Optional plugins — two per line
            ImGui.TextUnformatted(Loc.Get("Settings.Plugins.Optional"));
            ImGui.SameLine();
            DrawHelpText(Loc.Get("Settings.Plugins.Optional.Hint"));

            var optionalPlugins = new (string Name, bool Exists, string? Reason)[]
            {
                ("SimpleHeels", _heelsExists, null),
                ("Customize+", _customizePlusExists, null),
                ("Honorific", _honorificExists, null),
                ("PetNicknames", _petNamesExists, null),
                ("Moodles", _moodlesExists, null),
                ("Brio", _brioExists, null),
                ("A Quest Reborn", _questRebornExists, null),
                ("A Realm Repopulated", _aRealmRepopulatedExists, null),
                ("Stagehand", _stagehandExists, _stagehandUnavailableReason),
            };
            if (ImGui.BeginTable("##OptionalPlugins", 2, ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("##col1", ImGuiTableColumnFlags.None, 130f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("##col2", ImGuiTableColumnFlags.None);
                for (int pi = 0; pi < optionalPlugins.Length; pi++)
                {
                    if (pi % 2 == 0) ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    DrawPluginEntry(optionalPlugins[pi].Name, optionalPlugins[pi].Exists, check, cross, optionalPlugins[pi].Reason);
                }
                ImGui.EndTable();
            }

            ImGuiHelpers.ScaledDummy(4f);

            // Detected plugins
            ImGui.TextUnformatted(Loc.Get("Settings.Plugins.Detected"));
            ImGui.SameLine();
            DrawHelpText(Loc.Get("Settings.Plugins.Detected.Hint"));
            if (ImGui.BeginTable("##DetectedPlugins", 2, ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("##col1", ImGuiTableColumnFlags.None, 130f * ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("##col2", ImGuiTableColumnFlags.None);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                DrawPluginEntry("Chat2", _chatTwoExists, check, cross);
                ImGui.SameLine();
                DrawHelpText(Loc.Get("Settings.Plugins.Chat2.Hint"));
                ImGui.TableNextColumn();
                DrawPluginEntry("Chat Proximity", _chatProximityExists, check, cross);
                ImGui.SameLine();
                DrawHelpText(Loc.Get("Settings.Plugins.ChatProximity.Hint"));
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                DrawPluginEntry("ChatAlert", _chatAlertExists, check, cross);
                ImGui.SameLine();
                DrawHelpText(Loc.Get("Settings.Plugins.ChatAlert.Hint"));
                ImGui.TableNextColumn();
                DrawPluginEntry("SimpleTweaks", _simpleTweaksExists, check, cross);
                ImGui.SameLine();
                DrawHelpText(Loc.Get("Settings.Plugins.SimpleTweaks.Hint"));
                ImGui.EndTable();
            }
        }

        if (!_penumbraExists || !_glamourerExists)
        {
            return false;
        }

        return true;
    }

    private void DrawPluginEntry(string name, bool exists, FontAwesomeIcon check, FontAwesomeIcon cross, string? unavailableReason = null)
    {
        ImGui.TextUnformatted(name);
        ImGui.SameLine();
        IconText(exists ? check : cross, GetSuccessColor(exists));
        if (!exists && !string.IsNullOrEmpty(unavailableReason))
            AttachToolTip(unavailableReason);
    }

    public int DrawServiceSelection(bool selectOnChange = false, bool intro = false)
    {
        IReadOnlyList<int> selectable = _serverConfigurationManager.GetSelectableServerIndices();
        int currentIndex = _serverConfigurationManager.CurrentServerIndex;
        if (selectable.Count == 0)
            return currentIndex;

        if (_serverSelectionIndex == -1)
        {
            _serverSelectionIndex = currentIndex;
        }
        if (!selectable.Contains(_serverSelectionIndex))
        {
            _serverSelectionIndex = selectable[0];
        }

        string ServerLabel(int i)
        {
            string name = _serverConfigurationManager.GetServerByIndex(i).ServerName;
            return i == currentIndex
                ? string.Format(CultureInfo.CurrentCulture, Loc.Get("Settings.Advanced.Server.CurrentEntry"), name)
                : name;
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Loc.Get("Settings.Advanced.Server.Select"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Min(250 * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));
        if (UiSharedService.BeginCombo("##serviceSelection", ServerLabel(_serverSelectionIndex)))
        {
            foreach (int i in selectable)
            {
                using var id = ImRaii.PushId(i);
                bool isSelected = _serverSelectionIndex == i;
                if (ImGui.Selectable(ServerLabel(i), isSelected))
                {
                    _serverSelectionIndex = i;
                    if (selectOnChange)
                    {
                        _serverConfigurationManager.SelectServer(i);
                    }
                }

                if (isSelected)
                {
                    ImGui.SetItemDefaultFocus();
                }
            }

            UiSharedService.EndCombo();
        }

        if (intro)
            return _serverSelectionIndex;

        ImGui.SameLine();
        string connectLabel = _serverSelectionIndex == currentIndex
            ? Loc.Get("Settings.Advanced.Server.Reconnect")
            : Loc.Get("Settings.Advanced.Server.Connect");
        if (IconTextButton(FontAwesomeIcon.Link, connectLabel))
        {
            _serverConfigurationManager.SelectServer(_serverSelectionIndex);
            _ = ConnectToCurrentServerAsync();
        }

        return _serverSelectionIndex;
    }

    private async Task ConnectToCurrentServerAsync()
    {
        try
        {
            await _apiController.CreateConnections().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Connexion au serveur sélectionné impossible");
        }
    }

    public Vector2 GetIconButtonSize(FontAwesomeIcon icon)
    {
        using var font = IconFont.Push();
        return ImGuiHelpers.GetButtonSize(icon.ToIconString());
    }

    public Vector2 GetIconData(FontAwesomeIcon icon)
    {
        using var font = IconFont.Push();
        return ImGui.CalcTextSize(icon.ToIconString());
    }

    public void IconText(FontAwesomeIcon icon, uint color)
    {
        FontText(icon.ToIconString(), IconFont, color);
    }

    public void IconText(FontAwesomeIcon icon, Vector4? color = null)
    {
        IconText(icon, color == null ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(color.Value));
    }

    public ProfileImageTextureCache ProfileTextures { get; }

    public IDalamudTextureWrap LoadImage(byte[] imageData)
    {
        if (imageData.Length == 0)
        {
            return CreateEmptyTexture();
        }
        try
        {
            Logger.LogTrace("Creating texture from image data, size: {size}", imageData.Length);
            return _textureProvider.CreateFromImageAsync(imageData).Result;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to create texture from image data");
            return CreateEmptyTexture();
        }
    }

    public async Task<IDalamudTextureWrap> LoadImageOrEmptyAsync(byte[] imageData)
    {
        if (imageData.Length == 0)
        {
            return CreateEmptyTexture();
        }
        try
        {
            Logger.LogTrace("Creating texture from image data, size: {size}", imageData.Length);
            return await _textureProvider.CreateFromImageAsync(imageData).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to create texture from image data");
            return CreateEmptyTexture();
        }
    }

    private IDalamudTextureWrap CreateEmptyTexture() =>
        _textureProvider.CreateEmpty(new()
        {
            Width = 256,
            Height = 256,
            DxgiFormat = 3,
            Pitch = 1024
        }, cpuRead: false, cpuWrite: false);

    public Task<IDalamudTextureWrap> LoadImageAsync(byte[] imageData) =>
        _textureProvider.CreateFromImageAsync(imageData);

    internal static void DistanceSeparator()
    {
        ImGuiHelpers.ScaledDummy(5);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(5);
    }

    [LibraryImport("user32")]
    internal static partial short GetKeyState(int nVirtKey);

    private static void CenterWindow(float width, float height, ImGuiCond cond = ImGuiCond.None)
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetWindowPos(new Vector2(center.X - width / 2, center.Y - height / 2), cond);
    }

    private static void FontText(string text, IFontHandle font, Vector4? color = null)
    {
        FontText(text, font, color == null ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(color.Value));
    }

    private static void FontText(string text, IFontHandle font, uint color)
    {
        using var pushedFont = font.Push();
        using var pushedColor = ImRaii.PushColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
    }

    public sealed record IconScaleData(Vector2 IconSize, Vector2 NormalizedIconScale, float OffsetX, float IconScaling);

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;

        base.Dispose(disposing);

        DetachGlassConfig();

        UidFont.Dispose();
        GameFont.Dispose();
        LargeIconFont.Dispose();
        SetListFonts(null, null);
    }

    private static void SetListFonts(IFontHandle? compact, IFontHandle? large)
    {
        _listFontCompact?.Dispose();
        _listFontCompact = compact;
        _listFontLarge?.Dispose();
        _listFontLarge = large;
    }
}