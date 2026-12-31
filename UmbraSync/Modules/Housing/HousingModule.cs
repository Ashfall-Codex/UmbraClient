using Dalamud.Interface;
using Dalamud.Plugin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UmbraSync.MareConfiguration;
using UmbraSync.Modules.Housing.Services;
using UmbraSync.Modules.Housing.UI;
using UmbraSync.Services;
using UmbraSync.Services.Mediator;
using UmbraSync.UI;
using NpcPoseCatalog = UmbraSync.Modules.Housing.Services.NpcPoseCatalog;

namespace UmbraSync.Modules.Housing;

public sealed class HousingModule : IUmbraModule
{
    public ModuleId Id => ModuleId.Housing;
    public string TitleKey => "Modules.Housing.Title";
    public string DescriptionKey => "Modules.Housing.Desc";
    public FontAwesomeIcon Icon => FontAwesomeIcon.Home;

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<HousingFurnitureScanner>();
        services.AddSingleton<HousingFurnitureRedrawService>();
        services.AddSingleton<HousingShareManager>();
        services.AddSingleton<HousingFurnitureSyncService>();
        services.AddSingleton<ArrPathResolver>();
        services.AddSingleton<ArrScenarioFileService>();
        services.AddSingleton<HousingLoads>();
        services.AddSingleton(sp =>
        {
            var dalamudUtil = sp.GetRequiredService<DalamudUtilService>();
            return new ArrivalConsent(() => Environment.TickCount64, () => dalamudUtil.LastLoading);
        });
        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<UmbraConfigService>();
            return new VisitSwitches(() => configuration.Current.VisitSwitches ?? [], switches =>
            {
                configuration.Current.VisitSwitches = switches;
                configuration.Save();
            });
        });
        services.AddSingleton<NpcSceneFileResolver>();
        services.AddSingleton(sp => new NpcLightTextureMemory(sp.GetRequiredService<ILogger<NpcLightTextureMemory>>(),
            sp.GetRequiredService<IDalamudPluginInterface>().ConfigDirectory.FullName));
        services.AddSingleton<NpcTextureLightener>();
        services.AddSingleton<HousingScenarioManager>();
        services.AddSingleton<HousingScenarioSyncService>();
        services.AddSingleton<NativeNpcSpawner>();
        services.AddSingleton<LookAtService>();
        services.AddSingleton<NpcLiveAppearanceService>();
        services.AddSingleton(sp => new HousingNpcScenarioStore(sp.GetRequiredService<ILogger<HousingNpcScenarioStore>>(),
            sp.GetRequiredService<IDalamudPluginInterface>().ConfigDirectory.FullName));
        services.AddSingleton(sp => new DecorNpcStore(sp.GetRequiredService<ILogger<DecorNpcStore>>(),
            sp.GetRequiredService<IDalamudPluginInterface>().ConfigDirectory.FullName));
        services.AddSingleton<NpcPoseCatalog>();
        services.AddSingleton<HousingGroundService>();
        services.AddSingleton<HousingNpcScenarioService>();
        services.AddSingleton<HousingOwnershipService>();
        services.AddSingleton<StageShareManager>();
        services.AddSingleton<PlaceManager>();
        services.AddSingleton<StageShareSyncService>();
        services.AddSingleton<DecorCatalogManager>();
        services.AddSingleton<DecorNpcService>();
        services.AddSingleton<DecorReportPopupHandler>();
        services.AddSingleton<VisitShareSource>();
        services.AddSingleton<ArrivalOfferService>();
        services.AddSingleton<VisitDisplays>();
        services.AddSingleton<ContentUpdateService>();
        services.AddSingleton<PlaceTitleRenderer>();
        services.AddSingleton<PlaceTitleSource>();
        services.AddSingleton<PlaceTitleService>();

        services.AddHostedService(sp => sp.GetRequiredService<HousingFurnitureSyncService>());
        services.AddHostedService(sp => sp.GetRequiredService<HousingScenarioSyncService>());
        services.AddHostedService(sp => sp.GetRequiredService<HousingNpcScenarioService>());
        services.AddHostedService(sp => sp.GetRequiredService<HousingOwnershipService>());
        services.AddHostedService(sp => sp.GetRequiredService<StageShareSyncService>());
        services.AddHostedService(sp => sp.GetRequiredService<DecorNpcService>());
        services.AddHostedService(sp => sp.GetRequiredService<ArrivalOfferService>());
        services.AddHostedService(sp => sp.GetRequiredService<ContentUpdateService>());
        services.AddHostedService(sp => sp.GetRequiredService<PlaceTitleService>());

        services.AddScoped<HousingNpcSceneEditorUi>();
        services.AddScoped<WindowMediatorSubscriberBase>(sp => sp.GetRequiredService<HousingNpcSceneEditorUi>());
        services.AddScoped<WindowMediatorSubscriberBase, HousingNpcGizmoOverlayUi>();
        services.AddScoped<WindowMediatorSubscriberBase, HousingLoadingOverlayUi>();
        services.AddScoped<WindowMediatorSubscriberBase, ArrivalOfferUi>();
        services.AddScoped<WindowMediatorSubscriberBase, ContentUpdateUi>();
        services.AddScoped<WindowMediatorSubscriberBase, PlaceTitleOverlayUi>();
    }
}
