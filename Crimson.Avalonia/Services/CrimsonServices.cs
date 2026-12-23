using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Providers.Ubisoft;
using Crimson.Utils;
using Crimson.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        var host = _host;
        _host = null;
        if (host is null) return;

        // Some services only dispose asynchronously. Off the UI thread, so none can wait on it; bounded, so a
        // stuck transfer cannot keep the process alive.
        Task.Run(async () =>
        {
            if (host is IAsyncDisposable disposable) await disposable.DisposeAsync();
            else host.Dispose();
        }).Wait(TimeSpan.FromSeconds(10));
    }

    private static void ConfigureServices(HostBuilderContext context, IServiceCollection services)
    {
        services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.AddSingleton<IFolderLauncher, AvaloniaFolderLauncher>();
        services.AddSingleton<Serilog.ILogger>(_ => CreateLogger());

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
        // A stored sign-in password is only readable by this Windows account.
        services.AddSingleton<IUserCredentialProtector>(_ => WindowsCredentialProtector.ForCurrentUser());
        services.AddSingleton<DialogCoordinator>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<ElevationNotice>();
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
        services.AddSingleton(provider => new GameShortcutManager(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("Artwork"),
            provider.GetRequiredService<Serilog.ILogger>(),
            provider.GetServices<IProviderContentPolicy>()));
        services.AddSingleton<IGameShortcutManager>(provider => provider.GetRequiredService<GameShortcutManager>());
        services.AddSingleton<IInstallPermissionChecker, FileSystemInstallPermissionChecker>();

        services.AddEpicLauncher();
        services.AddUbisoftLauncher(AppPaths.AppData);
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
        services.AddTransient<GameImportViewModel>();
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

    private static HttpMessageHandler CreateSecureHttpHandler() => new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        MaxConnectionsPerServer = 16
    };
}
