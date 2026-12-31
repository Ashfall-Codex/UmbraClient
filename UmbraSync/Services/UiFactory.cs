using Dalamud.Interface.ImGuiFileDialog;
using Microsoft.Extensions.Logging;
using UmbraSync.API.Dto.Group;
using UmbraSync.Interop.Ipc;
using UmbraSync.PlayerData.Pairs;
using UmbraSync.Services.Mediator;
using UmbraSync.MareConfiguration;
using UmbraSync.Modules.Discovery.Services;
using UmbraSync.Modules.Rp.Services;
using UmbraSync.Services.ServerConfiguration;
using UmbraSync.UI;
using UmbraSync.UI.Components;
using UmbraSync.UI.Handlers;

namespace UmbraSync.Services;

public class UiFactory(
    ILoggerFactory loggerFactory,
    MareMediator mareMediator,
    ApiController apiController,
    UiSharedService uiSharedService,
    PairManager pairManager,
    ServerConfigurationManager serverConfigManager,
    UmbraProfileManager umbraProfileManager,
    PerformanceCollectorService performanceCollectorService,
    DalamudUtilService dalamudUtilService,
    FileDialogManager fileDialogManager,
    IpcManager ipcManager,
    UmbraConfigService mareConfigService,
    UidDisplayHandler uidDisplayHandler,
    CharaDataManager charaDataManager,
    SyncshellDiscoveryService? syncshellDiscoveryService = null,
    RpJournalService? rpJournalService = null)
{
    public SyncshellAdminUI CreateSyncshellAdminUi(GroupFullInfoDto dto)
    {
        return new SyncshellAdminUI(loggerFactory.CreateLogger<SyncshellAdminUI>(), mareMediator,
            apiController, uiSharedService, pairManager, syncshellDiscoveryService, dto, performanceCollectorService,
            dalamudUtilService, fileDialogManager, umbraProfileManager, uidDisplayHandler,
            (pair, group, member) => new DrawGroupPair("admin" + group.GID + pair.UserData.UID, pair, apiController, mareMediator, group, member,
                uidDisplayHandler, uiSharedService, charaDataManager, autoDetectRequestService: null, serverConfigManager, mareConfigService, loggerFactory.CreateLogger<DrawGroupPair>())
            {
                ModerationOnly = true,
            });
    }

    public StandaloneProfileUi CreateStandaloneProfileUi(Pair pair)
    {
        return new StandaloneProfileUi(loggerFactory.CreateLogger<StandaloneProfileUi>(), mareMediator,
            uiSharedService, serverConfigManager, mareConfigService, umbraProfileManager, apiController, pair, performanceCollectorService,
            ipcManager, dalamudUtilService, rpJournalService);
    }

    public PermissionWindowUI CreatePermissionPopupUi(Pair pair)
    {
        return new PermissionWindowUI(loggerFactory.CreateLogger<PermissionWindowUI>(), pair,
            mareMediator, uiSharedService, apiController, performanceCollectorService);
    }

    public PlayerAnalysisUI CreatePlayerAnalysisUi(Pair pair)
    {
        return new PlayerAnalysisUI(loggerFactory.CreateLogger<PlayerAnalysisUI>(), pair,
            mareMediator, uiSharedService, performanceCollectorService);
    }
}