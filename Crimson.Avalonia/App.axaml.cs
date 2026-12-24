using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Crimson.Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Providers;
using Serilog;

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
            SmoothScroll.Enable();
            var window = new MainWindow();
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => CrimsonServices.Dispose();

            ActivationRouter.Attach(received => HandleActivation(window, received));
            // A plain start needs no routing; from another process it means "show the window".
            if (desktop.Args is { Length: > 0 } args) ActivationRouter.Handle(args);
            _ = Task.Run(GameShortcutSetup.Prepare);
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
            // Shortcuts from older builds carry the unqualified Epic app name.
            var id = GameId.Parse(appName);
            var provider = CrimsonServices.Get<LauncherRegistry>().Get(id.ProviderId);
            var accounts = CrimsonServices.Get<LauncherAuthentication>();
            if (provider.Authentication.AuthenticationStatus != AuthenticationStatus.LoggedIn &&
                await accounts.CheckAuthStatus(id.ProviderId) != AuthenticationStatus.LoggedIn)
            {
                window.ShowFromTray();
                accounts.RequestSignIn(id.ProviderId);
                return;
            }

            var library = CrimsonServices.Get<LauncherLibrary>();
            var installs = CrimsonServices.Get<LauncherInstaller>();
            var games = await library.GetLibraryDataFor(id.ProviderId);
            if (games.Any(game => game.Id == id) && installs.GetActiveOperationForGame(id.ToString()) is null)
            {
                if (await library.LaunchApp(id.ToString()))
                    return;
                if (library.LastLaunchError is { Length: > 0 } reason)
                    window.ShowLaunchFailure(id.ToString(), reason);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException)
        {
            CrimsonServices.Get<ILogger>().Warning("Shortcut names a game this build cannot launch: {AppName}", appName);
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
