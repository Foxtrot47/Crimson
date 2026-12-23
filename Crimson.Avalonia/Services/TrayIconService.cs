using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Crimson.Core;
using Crimson.Providers;

namespace Crimson.Avalonia.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly TrayIcon _trayIcon;
    private readonly NativeMenu _menu = new();
    private readonly Action _showWindow;
    private readonly Action _exit;
    private readonly Action<string> _launchGame;
    private bool _disposed;

    public TrayIconService(Action showWindow, Action exit, Action<string> launchGame)
    {
        _showWindow = showWindow;
        _exit = exit;
        _launchGame = launchGame;

        _trayIcon = new TrayIcon
        {
            ToolTipText = "Crimson",
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Crimson.Avalonia/Assets/Crimson.ico"))),
            Menu = _menu
        };
        _trayIcon.Clicked += (_, _) => _showWindow();

        BuildMenu([]);
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { _trayIcon });
    }

    public void UpdateGames(IEnumerable<LauncherGame> games, bool isLoggedIn, Func<string, bool> hasOperation)
    {
        var items = TrayMenuPresenter.GetInstalledGames(games, isLoggedIn, hasOperation);
        BuildMenu(items);
    }

    private void BuildMenu(IReadOnlyList<TrayGameMenuItem> games)
    {
        _menu.Items.Clear();

        var open = new NativeMenuItem(TrayMenuPresenter.EscapeMenuText("Open Crimson"));
        open.Click += (_, _) => _showWindow();
        _menu.Add(open);

        if (games.Count > 0)
        {
            _menu.Add(new NativeMenuItemSeparator());
            foreach (var game in games)
            {
                var item = new NativeMenuItem(TrayMenuPresenter.EscapeMenuText(game.Title))
                {
                    IsEnabled = game.CanLaunch
                };
                var appName = game.AppName;
                item.Click += (_, _) => _launchGame(appName);
                _menu.Add(item);
            }
        }

        _menu.Add(new NativeMenuItemSeparator());
        var exit = new NativeMenuItem(TrayMenuPresenter.EscapeMenuText("Exit Crimson"));
        exit.Click += (_, _) => _exit();
        _menu.Add(exit);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        TrayIcon.SetIcons(Application.Current!, null);
        _trayIcon.Dispose();
    }
}
