using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
using Crimson.Avalonia.Services;
using Crimson.Core;
using Serilog;

namespace Crimson.Avalonia.Views;

/// <summary>
/// Secondary window for store links that request a new window. It reuses the same launcher-request
/// interception and store script as the main store page.
/// </summary>
public sealed class StorePopupWindow : Window
{
    private readonly List<StorePopupWindow> _children = [];
    private readonly Func<string, Task<bool>> _handleLauncherRequest;
    private readonly ILogger _log;
    private readonly NativeWebView _webView;
    private bool _cancelledLauncherNavigation;

    public StorePopupWindow(Uri uri, Func<string, Task<bool>> handleLauncherRequest, ILogger log)
    {
        _handleLauncherRequest = handleLauncherRequest;
        _log = log;

        Title = "Crimson Store";
        Width = 1000;
        Height = 700;
        MinWidth = 480;
        MinHeight = 360;
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Crimson.Avalonia/Assets/Crimson.ico")));
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _webView = new NativeWebView { Source = uri };
        _webView.EnvironmentRequested += OnEnvironmentRequested;
        _webView.NavigationStarted += OnNavigationStarted;
        _webView.NavigationCompleted += OnNavigationCompleted;
        _webView.NewWindowRequested += OnNewWindowRequested;
        Content = _webView;

        Closed += OnClosed;
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        if (e is WindowsWebView2EnvironmentRequestedEventArgs windows)
            windows.UserDataFolder = AppPaths.WebViewData;
    }

    private async void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (e.Request is { } navigationUri && IsLauncherRequest(navigationUri))
        {
            _cancelledLauncherNavigation = true;
            e.Cancel = true;
            await _handleLauncherRequest(navigationUri.ToString());
        }
    }

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (_cancelledLauncherNavigation)
        {
            _cancelledLauncherNavigation = false;
            return;
        }

        if (!e.IsSuccess) return;

        try
        {
            await _webView.InvokeScript(StoreWebScript.Script);
        }
        catch (Exception exception)
        {
            _log.Warning("StorePopupWindow: could not apply store integration: {ErrorType}", exception.GetType().Name);
        }
    }

    private void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Request is not { } uri) return;

        if (IsLauncherRequest(uri))
        {
            _ = _handleLauncherRequest(uri.ToString());
            return;
        }

        var child = new StorePopupWindow(uri, _handleLauncherRequest, _log);
        child.Closed += (_, _) => _children.Remove(child);
        _children.Add(child);
        child.Show(this);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        foreach (var child in _children.ToArray())
            child.Close();
        _children.Clear();
        Content = null;
    }

    private static bool IsLauncherRequest(Uri uri)
    {
        if (uri.Scheme.Equals("com.epicgames.launcher", StringComparison.OrdinalIgnoreCase))
            return true;

        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               uri.Host.EndsWith(".ol.epicgames.com", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.Contains("/launcher/api/installer/download/", StringComparison.OrdinalIgnoreCase);
    }
}
