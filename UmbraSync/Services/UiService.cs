using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Microsoft.Extensions.Logging;
using UmbraSync.MareConfiguration;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;

namespace UmbraSync.Services;

public sealed class UiService : DisposableMediatorSubscriberBase
{
    private readonly List<WindowMediatorSubscriberBase> _createdWindows = [];
    private readonly IUiBuilder _uiBuilder;
    private readonly FileDialogManager _fileDialogManager;
    private readonly ILogger<UiService> _logger;
    private readonly UmbraConfigService _mareConfigService;
    private readonly IWindowSystem _windowSystem;
    private readonly BackdropBlur _backdropBlur;

    public UiService(ILogger<UiService> logger, IUiBuilder uiBuilder,
        UmbraConfigService mareConfigService, IWindowSystem windowSystem,
        IEnumerable<WindowMediatorSubscriberBase> windows,
        UiFactory uiFactory, FileDialogManager fileDialogManager, BackdropBlur backdropBlur,
        MareMediator mareMediator) : base(logger, mareMediator)
    {
        _logger = logger;
        _logger.LogTrace("Creating {type}", GetType().Name);
        _uiBuilder = uiBuilder;
        _mareConfigService = mareConfigService;
        _windowSystem = windowSystem;
        _fileDialogManager = fileDialogManager;
        _backdropBlur = backdropBlur;
        UiSharedService.Backdrop = backdropBlur;

        _uiBuilder.DisableGposeUiHide = true;
        _uiBuilder.Draw += Draw;
        _uiBuilder.OpenConfigUi += ToggleUi;
        _uiBuilder.OpenMainUi += ToggleMainUi;

        foreach (var window in windows)
        {
            _windowSystem.AddWindow(window);
        }

        Mediator.Subscribe<ProfileOpenStandaloneMessage>(this, (msg) =>
        {
            var existing = _createdWindows.Find(p => p is StandaloneProfileUi ui
                && string.Equals(ui.Pair.UserData.AliasOrUID, msg.Pair.UserData.AliasOrUID, StringComparison.Ordinal)) as StandaloneProfileUi;
            if (existing == null)
            {
                var window = uiFactory.CreateStandaloneProfileUi(msg.Pair);
                window.SelectCharacter(msg.CharName, msg.WorldId);
                _createdWindows.Add(window);
                _windowSystem.AddWindow(window);
            }
            else
            {
                existing.Pair = msg.Pair;
                if (string.IsNullOrEmpty(msg.CharName)) return;
                existing.SelectCharacter(msg.CharName, msg.WorldId);
                existing.IsOpen = true;
            }
        });

        Mediator.Subscribe<ProfileCloseStandaloneMessage>(this, (msg) =>
        {
            foreach (var window in _createdWindows.OfType<StandaloneProfileUi>()
                         .Where(ui => string.Equals(ui.Pair.UserData.UID, msg.Uid, StringComparison.Ordinal)))
            {
                window.IsOpen = false;
            }
        });

        Mediator.Subscribe<OpenSyncshellAdminPanel>(this, (msg) =>
        {
            if (!_createdWindows.Exists(p => p is SyncshellAdminUI ui
                && string.Equals(ui.GroupFullInfo.GID, msg.GroupInfo.GID, StringComparison.Ordinal)))
            {
                var window = uiFactory.CreateSyncshellAdminUi(msg.GroupInfo);
                _createdWindows.Add(window);
                _windowSystem.AddWindow(window);
            }
        });

        Mediator.Subscribe<OpenPermissionWindow>(this, (msg) =>
        {
            var existing = _createdWindows.OfType<PermissionWindowUI>()
                .FirstOrDefault(ui => string.Equals(ui.Pair.UserData.UID, msg.Pair.UserData.UID, StringComparison.Ordinal));
            if (existing == null)
            {
                var window = uiFactory.CreatePermissionPopupUi(msg.Pair);
                _createdWindows.Add(window);
                _windowSystem.AddWindow(window);
            }
            else
            {
                existing.Show(msg.Pair);
            }
        });

        Mediator.Subscribe<OpenPairAnalysisWindow>(this, (msg) =>
        {
            if (!_createdWindows.Exists(p => p is PlayerAnalysisUI ui
                && msg.Pair == ui.Pair))
            {
                var window = uiFactory.CreatePlayerAnalysisUi(msg.Pair);
                _createdWindows.Add(window);
                _windowSystem.AddWindow(window);
            }
        });

        Mediator.Subscribe<RemoveWindowMessage>(this, (msg) =>
        {
            _windowSystem.RemoveWindow(msg.Window);
            _createdWindows.Remove(msg.Window);
            msg.Window.Dispose();
        });
    }

    public void ToggleMainUi()
    {
        if (_mareConfigService.Current.HasValidSetup())
            Mediator.Publish(new UiToggleMessage(typeof(CompactUi)));
        else
            Mediator.Publish(new UiToggleMessage(typeof(IntroUi)));
    }

    public void ToggleUi()
    {
        if (_mareConfigService.Current.HasValidSetup())
            Mediator.Publish(new UiToggleMessage(typeof(SettingsUi)));
        else
            Mediator.Publish(new UiToggleMessage(typeof(IntroUi)));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _logger.LogTrace("Disposing {type}", GetType().Name);

        _windowSystem.RemoveAllWindows();

        foreach (var window in _createdWindows)
        {
            window.Dispose();
        }

        _uiBuilder.Draw -= Draw;
        UiSharedService.Backdrop = null;
        _uiBuilder.OpenConfigUi -= ToggleUi;
        _uiBuilder.OpenMainUi -= ToggleMainUi;
    }

    private void Draw()
    {
        _backdropBlur.Strength = UiSharedService.BlurStrength;
        _windowSystem.Draw();
        _backdropBlur.ReleaseIfIdle();
        _fileDialogManager.Draw();
    }
}