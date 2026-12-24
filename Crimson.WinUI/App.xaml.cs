using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Threading;
using System;
using Crimson.Core;
using Crimson.Providers.Epic;
using Crimson.Providers.Ubisoft;
using Crimson.Providers;
using Crimson.Repository;
using Crimson.Updates;
using Crimson.Utils;
using Crimson.ViewModels;
using Crimson.Views;
using H.NotifyIcon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Polly;
using Serilog;
using Windows.ApplicationModel.Activation;

namespace Crimson
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        // The .NET Generic Host provides dependency injection, configuration, logging, and other services.
        // https://docs.microsoft.com/dotnet/core/extensions/generic-host
        // https://docs.microsoft.com/dotnet/core/extensions/dependency-injection
        // https://docs.microsoft.com/dotnet/core/extensions/configuration
        // https://docs.microsoft.com/dotnet/core/extensions/logging
        public IHost Host
        {
            get;
        }
        public static bool HandleClosedEvents { get; set; } = true;
        internal static AppActivationArguments? InitialActivationArguments { get; set; }

        private static readonly object ActivationLock = new();
        private static readonly Queue<AppActivationArguments> EarlyActivations = new();
        private static App? _currentInstance;
        private readonly Queue<AppActivationArguments> _pendingActivations = new();
        private readonly DispatcherQueue _dispatcherQueue;
        private readonly SemaphoreSlim _authenticationGate = new(1, 1);

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            InitializeComponent();
            _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
            lock (ActivationLock)
            {
                _currentInstance = this;
                while (EarlyActivations.TryDequeue(out var activation))
                    _pendingActivations.Enqueue(activation);
            }
            this.UnhandledException += App_UnhandledException;

            Host = Microsoft.Extensions.Hosting.Host.
            CreateDefaultBuilder().
            UseContentRoot(AppContext.BaseDirectory).
            ConfigureServices((context, services) =>
            {
                services.AddSingleton<IUiDispatcher>(new WindowsUiDispatcher(_dispatcherQueue));
                services.AddSingleton<IFolderLauncher, WindowsFolderLauncher>();
                services.AddSingleton<ILogger>(provider =>
                {
                    var logDirectory = Path.Combine(GetAppDataPath(), "logs");
                    _ = Directory.CreateDirectory(logDirectory);
                    var logFilePath = Path.Combine(logDirectory, $"{DateTime.Now:yyyy-MM-dd}.txt");

                    var logger = new LoggerConfiguration()
                        .MinimumLevel.Information()
                        .WriteTo.File(
                            logFilePath,
                            rollingInterval: RollingInterval.Month,
                            rollOnFileSizeLimit: true,
                            retainedFileCountLimit: 30,
                            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}"
                        )
                        .CreateLogger();

                    Log.Logger = logger;
                    return logger;
                });
                services.AddSingleton<Storage>(provider => new Storage(
                    provider.GetRequiredService<ILogger>(),
                    GetAppDataPath(),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
                services.AddSingleton<IApplicationStorage>(provider => provider.GetRequiredService<Storage>());
                services.AddSingleton<SettingsManager>(provider => new SettingsManager(
                    provider.GetRequiredService<Storage>(),
                    provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SettingsManager>>(),
                    @"C:\Games\",
                    Path.Combine(GetAppDataPath(), "logs")));
                services.AddSingleton<ICredentialProtector, WindowsCredentialProtector>();
                // A stored sign-in password is only readable by this Windows account.
                services.AddSingleton<IUserCredentialProtector>(_ => WindowsCredentialProtector.ForCurrentUser());
                services.AddSingleton<DialogCoordinator>();
                services.AddSingleton<ElevationNotice>();
                services.AddSingleton<EpicInstallDiscovery>(_ => new EpicInstallDiscovery(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Epic", "EpicGamesLauncher", "Data", "Manifests")));
                services.AddSingleton<IArtworkCache>(provider => new ArtworkCache(
                    provider.GetRequiredService<IHttpClientFactory>().CreateClient("Artwork"),
                    provider.GetRequiredService<ILogger>(),
                    Path.Combine(GetAppDataPath(), "artwork"),
                    provider.GetServices<IProviderContentPolicy>()));
                services.AddSingleton<NotificationService>();
                services.AddSingleton<IGameProcessLauncher>(provider => new WindowsGameProcessLauncher(
                    provider.GetRequiredService<ILogger>()));
                services.AddSingleton<CloudSaveManager>();
                services.AddSingleton<ICloudSaveConflictSource>(provider => provider.GetRequiredService<CloudSaveManager>());
                services.AddSingleton<IInstallPermissionChecker, FileSystemInstallPermissionChecker>();
                services.AddHttpClient("Artwork").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AllowAutoRedirect = true, UseCookies = false, MaxConnectionsPerServer = 16
                });
                services.AddSingleton(provider => new GameShortcutManager(
                    provider.GetRequiredService<IHttpClientFactory>().CreateClient("Artwork"),
                    provider.GetRequiredService<ILogger>(), provider.GetServices<IProviderContentPolicy>()));
                services.AddSingleton<IGameShortcutManager>(provider => provider.GetRequiredService<GameShortcutManager>());
                // Redirects are followed by the updater itself so every hop can be checked against GitHub's hosts.
                services.AddHttpClient("Updates").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AllowAutoRedirect = false, UseCookies = false
                });
                services.AddSingleton<IUpdateSource>(provider => new GitHubReleaseSource(
                    provider.GetRequiredService<IHttpClientFactory>().CreateClient("Updates"), "Foxtrot47/Crimson",
                    DebugUpdateOverride.ApiBase));
                services.AddSingleton(provider => new UpdateDownloader(
                    provider.GetRequiredService<IHttpClientFactory>().CreateClient("Updates"),
                    provider.GetRequiredService<ILogger>()));
                services.AddSingleton<IUpdateInstaller>(provider => new WindowsPortableUpdateInstaller(
                    provider.GetRequiredService<IInstallPermissionChecker>()));
                services.AddSingleton(provider => new UpdateService(
                    provider.GetRequiredService<IUpdateSource>(),
                    provider.GetRequiredService<UpdateDownloader>(),
                    provider.GetRequiredService<IUpdateInstaller>(),
                    provider.GetRequiredService<SettingsManager>(),
                    provider.GetRequiredService<IUiDispatcher>(),
                    provider.GetRequiredService<ILogger>(),
                    ReleaseVersion.FromAssembly(typeof(App).Assembly),
                    PortableUpdateHelper.WorkDirectory,
                    Path.Combine(GetAppDataPath(), "update-failure.txt")));
                services.AddSingleton<UpdateGate>();
                services.AddSingleton(provider => new UpdatesViewModel(
                    provider.GetRequiredService<UpdateService>(),
                    provider.GetRequiredService<SettingsManager>(),
                    provider.GetRequiredService<UpdateGate>().GetBlock));
                services.AddEpicLauncher();
                services.AddSingleton<ILauncherFrontend, EpicFrontend>();
                services.AddUbisoftLauncher(GetAppDataPath());
                services.AddSingleton<ILauncherFrontend, UbisoftFrontend>();
                services.AddSingleton<LauncherRegistry>(provider => new LauncherRegistry(
                    provider.GetServices<ILauncherProvider>()));
                services.AddSingleton<LauncherFrontendRegistry>();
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
            }).
            Build();
        }

        /// <summary>
        /// Game shortcuts open <c>crimson:</c> URIs. A package declares the protocol in its manifest; an unpackaged
        /// build registers it for its current location, so a moved portable folder keeps working.
        /// </summary>
        private static void PrepareGameShortcuts()
        {
            if (!GameShortcutManager.IsPackaged() && Environment.ProcessPath is { } executable)
            {
                try
                {
                    ActivationRegistrationManager.RegisterForProtocolActivation(
                        GameLaunchRequest.ProtocolScheme, executable + ",0", "Crimson", executable);
                }
                catch (Exception ex)
                {
                    GetService<ILogger>().Warning(ex, "Failed to register the {Scheme} protocol", GameLaunchRequest.ProtocolScheme);
                }
            }

            GetService<GameShortcutManager>().UpgradeLegacyShortcuts();
        }

        private static string GetAppDataPath() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Crimson");

        /// <summary>
        /// Invoked when the application is launched normally by the end user.  Other entry points
        /// will be used such as when the application is launched to open a specific file.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            AppLanguage.Apply(GetService<SettingsManager>().Language);
            m_window = new MainWindow();
            m_window.Closed += OnExit;

            var activationArguments = InitialActivationArguments;
            InitialActivationArguments = null;
            if (activationArguments is not null && TryGetLaunchAppName(activationArguments, out var appName))
                await LaunchFromShortcutAsync(appName);
            else
                ShowMainWindow();
            _ = Task.Run(PrepareGameShortcuts);
            WireUpdates();
            _ = Task.Run(StartUpdatesAsync);
            // A shortcut checks only its own store; the rest of the app needs every account answered.
            await Task.Run(EnsureAuthenticationAsync);

            while (_pendingActivations.TryDequeue(out var pending))
                await ProcessActivationAsync(pending);
        }

        internal static void RouteActivation(AppActivationArguments arguments)
        {
            lock (ActivationLock)
            {
                if (_currentInstance is null)
                {
                    EarlyActivations.Enqueue(arguments);
                    return;
                }

                _currentInstance.HandleActivation(arguments);
            }
        }

        private void HandleActivation(AppActivationArguments arguments)
        {
            _dispatcherQueue.TryEnqueue(async () =>
            {
                if (m_window is null)
                {
                    _pendingActivations.Enqueue(arguments);
                    return;
                }

                await ProcessActivationAsync(arguments);
            });
        }

        private async Task ProcessActivationAsync(AppActivationArguments arguments)
        {
            if (TryGetLaunchAppName(arguments, out var appName))
                await LaunchFromShortcutAsync(appName);
            else
                ShowMainWindow();
        }

        private static bool TryGetLaunchAppName(AppActivationArguments arguments, out string appName)
        {
            if (arguments.Kind == ExtendedActivationKind.Protocol &&
                arguments.Data is IProtocolActivatedEventArgs protocolArguments)
                return GameLaunchRequest.TryParse(protocolArguments.Uri, out appName);

            if (arguments.Data is ILaunchActivatedEventArgs launchArguments)
                return GameLaunchRequest.TryParseCommandLine(launchArguments.Arguments, out appName);

            appName = string.Empty;
            return false;
        }

        private async Task LaunchFromShortcutAsync(string appName)
        {
            GameId id;
            try
            {
                id = GameId.Parse(appName);
                GetService<LauncherRegistry>().Get(id.ProviderId);
            }
            catch (ArgumentException) { ShowMainWindow(); return; }
            catch (KeyNotFoundException) { ShowMainWindow(); return; }
            var authenticationStatus = await GetService<LauncherAuthentication>().CheckAuthStatus(id.ProviderId);
            string? failure = null;
            if (authenticationStatus == AuthenticationStatus.LoggedIn)
            {
                var libraryManager = GetService<LauncherLibrary>();
                var installer = GetService<LauncherInstaller>();
                var library = await libraryManager.GetLibraryDataFor(id.ProviderId);
                if (library.Any(game => game.Id == id) &&
                    installer.GetActiveOperationForGame(id.ToString()) is null)
                {
                    if (await libraryManager.LaunchApp(id.ToString())) return;
                    failure = libraryManager.LastLaunchError;
                }
            }

            ShowMainWindow();
            if (authenticationStatus != AuthenticationStatus.LoggedIn)
                GetService<LauncherAuthentication>().RequestSignIn(id.ProviderId);
            else if (!string.IsNullOrWhiteSpace(failure))
                (m_window as MainWindow)?.ShowLaunchFailure(id.ToString(), failure);
        }

        private async Task EnsureAuthenticationAsync()
        {
            await _authenticationGate.WaitAsync();
            try
            {
                await GetService<LauncherAuthentication>().CheckAllAuthStatuses();
                await GetService<LauncherLibrary>().GetLibraryData();
                await GetService<LauncherInstaller>().LoadPendingInstalls();
            }
            finally { _authenticationGate.Release(); }
        }

        private void WireUpdates()
        {
            var updates = GetService<UpdatesViewModel>();
            updates.ExitRequested += () => _dispatcherQueue.TryEnqueue(() => (m_window as MainWindow)?.ExitApplication());
            updates.OpenReleasePageRequested += page => _dispatcherQueue.TryEnqueue(async () =>
            {
                try { _ = await Windows.System.Launcher.LaunchUriAsync(page); }
                catch (Exception ex) { GetService<ILogger>().Warning(ex, "Could not open the release page"); }
            });
        }

        private async Task StartUpdatesAsync()
        {
            try
            {
                var updates = GetService<UpdateService>();
                DebugUpdateOverride.ForceNextCheck(GetService<SettingsManager>());
                updates.CleanUp();
                if (updates.TakeInstallFailure() is { } reason)
                {
                    GetService<ILogger>().Warning("The previous update was rolled back: {Reason}", reason);
                    _dispatcherQueue.TryEnqueue(() => (m_window as MainWindow)?.ShowUpdateFailure());
                }
                await updates.CheckAsync(automatic: true);
            }
            catch (Exception ex)
            {
                GetService<ILogger>().Warning(ex, "Starting the update check failed");
            }
        }

        private void ShowMainWindow()
        {
            m_window?.Show();
            m_window?.Activate();
        }

        protected void OnExit(object sender, WindowEventArgs args)
        {
            if (HandleClosedEvents)
            {
                args.Handled = true;
                m_window.Hide();
            }
        }

        private Window? m_window;

        public Window GetWindow()
        {
            return m_window ?? throw new InvalidOperationException("The main window has not been created.");
        }
        public static IEnumerable<T> GetServices<T>() where T : class
        {
            var services = (App.Current as App)?.Host.Services;
            if (services?.GetService(typeof(IEnumerable<T>)) is IEnumerable<T> all) return all;
            return services?.GetService(typeof(T)) is T single ? new[] { single } : Array.Empty<T>();
        }

        public static T GetService<T>() where T : class
        {
            if ((App.Current as App)!.Host.Services.GetService(typeof(T)) is not T service)
            {
                throw new ArgumentException($"{typeof(T)} needs to be registered in ConfigureServices within App.xaml.cs.");
            }

            return service;
        }

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            var logger = Host?.Services?.GetService(typeof(ILogger)) as ILogger;
            logger?.Fatal(e.Exception, "Unhandled exception occurred");
        }
    }
}
