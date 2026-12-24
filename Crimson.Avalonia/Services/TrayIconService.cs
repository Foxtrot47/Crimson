using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Providers;
using Crimson.Resources;

namespace Crimson.Avalonia.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly TrayIcon _trayIcon;
    private readonly NativeMenu _menu = new();
    private readonly MainWindow _window;
    private IReadOnlyList<TrayGameMenuItem> _games = [];
    private bool _disposed;

    public TrayIconService(MainWindow window)
    {
        _window = window;
        _trayIcon = new TrayIcon
        {
            ToolTipText = UiStrings.Crimson,
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Crimson.Avalonia/Assets/Crimson.ico"))),
            Menu = _menu
        };
        _trayIcon.Clicked += (_, _) => _window.ToggleFromTray();

        BuildMenu();
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { _trayIcon });
    }

    public void UpdateGames(IEnumerable<LauncherGame> games, bool isLoggedIn, Func<string, bool> hasOperation)
    {
        // Operation progress lands here many times a second; rebuilding would close an open menu.
        var items = TrayMenuPresenter.GetInstalledGames(games, isLoggedIn, hasOperation);
        if (items.SequenceEqual(_games)) return;
        _games = items;
        BuildMenu();
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        AddItem(UiStrings.Library, _window.OpenLibraryFromTray);
        AddItem(UiStrings.Store, _window.OpenStoreFromTray);
        _menu.Add(new NativeMenuItemSeparator());
        foreach (var game in _games)
            AddItem(game.Title, () => _window.LaunchGameFromTray(game.AppName), game.CanLaunch);
        if (_games.Count == 0)
            AddItem(UiStrings.NoInstalledGames, () => { }, isEnabled: false);
        _menu.Add(new NativeMenuItemSeparator());
        AddItem(UiStrings.Exit, _window.ExitApplication);
    }

    private void AddItem(string text, Action action, bool isEnabled = true)
    {
        var item = new NativeMenuItem(text) { IsEnabled = isEnabled };
        item.Click += (_, _) => action();
        _menu.Add(item);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        TrayIcon.SetIcons(Application.Current!, null);
        _trayIcon.Dispose();
    }
}
