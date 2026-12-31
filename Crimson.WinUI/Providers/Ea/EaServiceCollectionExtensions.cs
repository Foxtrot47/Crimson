using System;
using System.Net.Http;
using Crimson.Core;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Crimson.Providers.Ea;

public static class EaServiceCollectionExtensions
{
    public static IServiceCollection AddEaLauncher(this IServiceCollection services, string crimsonDataRoot)
    {
        var root = ProviderDataPaths.ForProvider(crimsonDataRoot, EaLauncherProvider.ProviderId);
        services.AddHttpClient("EaApi", client => client.Timeout = TimeSpan.FromSeconds(60))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(EaRuntime.CreateApiHandler);
        services.AddHttpClient("EaContent", client => client.Timeout = TimeSpan.FromMinutes(2))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton(provider => new EaApi(provider.GetRequiredService<IHttpClientFactory>().CreateClient("EaApi")));
        services.AddSingleton(_ => EaBundledClient.Load());
        services.AddSingleton<IEaSessionStore>(provider => new EaSessionStore(root, provider.GetRequiredService<IUserCredentialProtector>()));
        services.AddSingleton<IEaMachineProbe, EaMachineProbe>();
        services.AddSingleton<EaAuthentication>();
        services.AddSingleton(provider => new EaCatalog(provider.GetRequiredService<EaAuthentication>(),
            provider.GetRequiredService<EaApi>(), root, provider.GetRequiredService<IUserCredentialProtector>(),
            provider.GetRequiredService<ILogger>()));
        services.AddSingleton(new EaInstalledStore(root));
        services.AddSingleton<IEaInstallPlatform, EaInstallPlatform>();
        services.AddSingleton<IEaRuntime, EaRuntime>();
        // Cloud save objects live on signed storage URLs carrying credentials; strip HTTP logging.
        services.AddHttpClient("EaCloudSaves", client => client.Timeout = TimeSpan.FromMinutes(5))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton(provider => new EaCloudSaves(root, new EaCloudSync(provider.GetRequiredService<EaApi>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("EaCloudSaves")), provider.GetRequiredService<ILogger>()));
        services.AddSingleton<ICloudSaveConflictSource>(provider => provider.GetRequiredService<EaCloudSaves>());
        services.AddSingleton(provider => new EaLibrary(provider.GetRequiredService<EaAuthentication>(),
            provider.GetRequiredService<EaCatalog>(), provider.GetRequiredService<EaInstalledStore>(),
            provider.GetRequiredService<IEaRuntime>(), provider.GetRequiredService<ILogger>(),
            appName => provider.GetRequiredService<EaInstallManager>().GetActiveOperationForGame(appName) is not null,
            provider.GetRequiredService<EaCloudSaves>()));
        services.AddSingleton(provider => new EaBattlelog(provider.GetRequiredService<EaAuthentication>(),
            provider.GetRequiredService<EaCatalog>(), provider.GetRequiredService<EaLibrary>(), provider.GetRequiredService<ILogger>()));
        services.AddSingleton(provider => new EaInstallManager(provider.GetRequiredService<EaAuthentication>(),
            provider.GetRequiredService<EaCatalog>(), provider.GetRequiredService<EaApi>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("EaContent"), provider.GetRequiredService<EaInstalledStore>(),
            provider.GetRequiredService<IEaInstallPlatform>(), provider.GetRequiredService<IGameShortcutManager>(),
            appName => provider.GetRequiredService<EaLibrary>().GetGameInfo(appName),
            appName => provider.GetRequiredService<EaLibrary>().IsRunning(appName), provider.GetRequiredService<ILogger>(),
            provider.GetRequiredService<IInstallPermissionChecker>()));
        services.AddSingleton<EaStoreGames>();
        services.AddSingleton<EaLauncherProvider>();
        services.AddSingleton<ILauncherProvider>(provider =>
        {
            // Nothing asks for the Battlelog bridge, so it starts with the provider whose library it follows.
            provider.GetRequiredService<EaBattlelog>();
            return provider.GetRequiredService<EaLauncherProvider>();
        });
        services.AddSingleton<ILauncherFrontend, EaFrontend>();
        services.AddSingleton<IProviderContentPolicy, EaContentPolicy>();
        return services;
    }
}
