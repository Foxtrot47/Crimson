using System;
using System.IO;
using System.Net.Http;
using Crimson.Core;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Repository;
using Crimson.Utils;
using Crimson.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Serilog;

namespace Crimson.Avalonia.Services;

/// <summary>
/// Builds the Crimson object graph for the Avalonia frontend. The registrations mirror the WinUI
/// composition root so both frontends use the same Core services and data locations.
/// </summary>
public static class CrimsonServices
{
    private static IHost? _host;

    public static IHost Host =>
        _host ?? throw new InvalidOperationException("Crimson services have not been initialised.");

    public static void Initialize()
    {
        if (_host is not null) return;

        _host = Microsoft.Extensions.Hosting.Host
            .CreateDefaultBuilder()
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureServices(ConfigureServices)
            .Build();

        AppLanguage.Apply(Get<SettingsManager>().Language);
    }

    public static T Get<T>() where T : class => Host.Services.GetRequiredService<T>();

    public static void Dispose()
    {
        _host?.Dispose();
        _host = null;
    }

    private static void ConfigureServices(HostBuilderContext context, IServiceCollection services)
    {
        services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.AddSingleton<IFolderLauncher, AvaloniaFolderLauncher>();
        services.AddSingleton<Serilog.ILogger>(_ => CreateLogger());

        services.AddHttpClient("EpicOAuth", ConfigureEpicClient)
            .ConfigurePrimaryHttpMessageHandler(CreateSecureHttpHandler);
        services.AddHttpClient("EpicApi", ConfigureEpicClient)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(CreateSecureHttpHandler)
            .AddResilienceHandler(
                "CustomPipeline",
                static builder =>
                {
                    builder.AddRetry(new HttpRetryStrategyOptions
                    {
                        BackoffType = DelayBackoffType.Exponential,
                        MaxRetryAttempts = 5,
                        UseJitter = true
                    });

                    builder.AddTimeout(TimeSpan.FromSeconds(5));
                });
        services.AddHttpClient("EpicContent", ConfigureEpicClient)
            .ConfigurePrimaryHttpMessageHandler(CreateSecureHttpHandler);
        services.AddHttpClient("EpicStore", ConfigureEpicStoreClient)
            .ConfigurePrimaryHttpMessageHandler(CreateSecureHttpHandler);
        services.AddHttpClient("Artwork")
            .ConfigurePrimaryHttpMessageHandler(CreateSecureHttpHandler);

        services.AddSingleton(provider => new Storage(
            provider.GetRequiredService<Serilog.ILogger>(),
            AppPaths.AppData,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        services.AddSingleton<IApplicationStorage>(provider => provider.GetRequiredService<Storage>());
        services.AddSingleton(provider => new SettingsManager(
            provider.GetRequiredService<Storage>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SettingsManager>>(),
            @"C:\Games\",
            AppPaths.Logs));
        services.AddSingleton<ICredentialProtector, WindowsCredentialProtector>();
        services.AddSingleton(provider => new EpicAuthManager(
            provider.GetRequiredService<Serilog.ILogger>(),
            provider.GetRequiredService<Storage>(),
            provider.GetRequiredService<ICredentialProtector>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("EpicOAuth")));
        services.AddSingleton<IEpicGamesRepository>(provider => new EpicGamesRepository(
            provider.GetRequiredService<EpicAuthManager>(),
            provider.GetRequiredService<Serilog.ILogger>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("EpicApi"),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("EpicContent"),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("EpicStore")));
        services.AddSingleton<DialogCoordinator>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<IArtworkCache>(provider => new ArtworkCache(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("Artwork"),
            provider.GetRequiredService<Serilog.ILogger>(),
            Path.Combine(AppPaths.AppData, "artwork"),
            provider.GetServices<IProviderContentPolicy>()));
        services.AddSingleton(_ => new EpicInstallDiscovery(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic",
            "EpicGamesLauncher",
            "Data",
            "Manifests")));
        services.AddSingleton<IGameProcessLauncher>(provider => new WindowsGameProcessLauncher(
            provider.GetRequiredService<Serilog.ILogger>()));
        services.AddSingleton<CloudSaveManager>();
        services.AddSingleton<ICloudSaveConflictSource>(provider => provider.GetRequiredService<CloudSaveManager>());
        services.AddSingleton<IProviderContentPolicy, EpicContentPolicy>();
        services.AddSingleton<EpicLibraryManager>();
        services.AddSingleton(provider => new GameShortcutManager(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("Artwork"),
            provider.GetRequiredService<Serilog.ILogger>(),
            provider.GetServices<IProviderContentPolicy>()));
        services.AddSingleton<IGameShortcutManager>(provider => provider.GetRequiredService<GameShortcutManager>());
        services.AddSingleton<IInstallPermissionChecker, FileSystemInstallPermissionChecker>();
        services.AddSingleton<EpicInstallManager>();
        services.AddSingleton(provider => new EpicDownloadManager(
            provider.GetRequiredService<Serilog.ILogger>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("EpicContent")));

        services.AddSingleton<ILauncherProvider, EpicLauncherProvider>();
        services.AddSingleton<LauncherRegistry>();
        services.AddSingleton<LauncherAuthentication>();
        services.AddSingleton<LauncherLibrary>();
        services.AddSingleton<LauncherInstaller>();
        services.AddSingleton<LauncherStores>();

        services.AddTransient<SettingsViewModel>();
        services.AddTransient<DownloadsViewModel>();
        services.AddTransient<LibraryViewModel>();
        services.AddTransient<GameInfoViewModel>();
        services.AddTransient<EpicImportViewModel>();
        services.AddTransient<AppInstallDialogViewModel>();
        services.AddSingleton<ThemeService>();
    }

    private static Serilog.ILogger CreateLogger()
    {
        var logDirectory = AppPaths.Logs;
        Directory.CreateDirectory(logDirectory);
        var logFilePath = Path.Combine(logDirectory, $"{DateTime.Now:yyyy-MM-dd}.txt");

        var logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                logFilePath,
                rollingInterval: RollingInterval.Month,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 30,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        Log.Logger = logger;
        return logger;
    }

    private static void ConfigureEpicClient(HttpClient client)
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "UELauncher/11.0.1-14907503+++Portal+Release-Live Windows/10.0.19041.1.256.64bit");
        client.Timeout = TimeSpan.FromSeconds(100);
    }

    private static void ConfigureEpicStoreClient(HttpClient client)
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "EpicGamesLauncher/14.0.8-22004686+++Portal+Release-Live");
        client.Timeout = TimeSpan.FromSeconds(10);
    }

    private static HttpMessageHandler CreateSecureHttpHandler() => new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        MaxConnectionsPerServer = 16
    };
}
