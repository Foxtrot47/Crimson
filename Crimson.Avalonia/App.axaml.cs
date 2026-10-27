using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Core;

namespace Crimson.Avalonia;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            CrimsonServices.Get<ThemeService>().Initialize();
            var window = new MainWindow();
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => CrimsonServices.Dispose();

            ActivationRouter.Attach(args => HandleActivation(window, args));
            ActivationRouter.Handle(desktop.Args ?? []);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void HandleActivation(MainWindow window, string[] args)
    {
        var appName = ParseAppName(args);
        if (appName is null)
        {
            window.ShowFromTray();
            return;
        }

        _ = LaunchAsync(window, appName);
    }

    private static async Task LaunchAsync(MainWindow window, string appName)
    {
        try
        {
            var auth = CrimsonServices.Get<AuthManager>();
            if (auth.AuthenticationStatus != AuthenticationStatus.LoggedIn)
                await auth.CheckAuthStatus();

            var library = CrimsonServices.Get<LibraryManager>();
            var installs = CrimsonServices.Get<InstallManager>();
            var libraryData = await library.GetLibraryData();
            if (libraryData.Any(game => game.AppName == appName) &&
                installs.GetActiveOperationForGame(appName) is null &&
                await library.LaunchApp(appName))
                return;
        }
        catch (Exception)
        {
            // Core logs the failure; fall back to showing the shell.
        }

        Dispatcher.UIThread.Post(window.ShowFromTray);
    }

    private static string? ParseAppName(string[] args)
    {
        foreach (var argument in args)
        {
            if (Uri.TryCreate(argument, UriKind.Absolute, out var uri) &&
                GameLaunchRequest.TryParse(uri, out var fromUri))
                return fromUri;
        }

        return GameLaunchRequest.TryParseCommandLine(string.Join(' ', args), out var appName)
            ? appName
            : null;
    }
}
