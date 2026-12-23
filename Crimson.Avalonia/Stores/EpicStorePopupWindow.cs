using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
using Crimson.Core;
using Crimson.Providers.Epic;
using Serilog;

namespace Crimson.Avalonia.Stores;

/// <summary>
/// Secondary window for store links that request a new window. It reuses the same launcher-request
/// interception and store script as the main store page.
/// </summary>
public sealed class EpicStorePopupWindow : Window
{
    private readonly List<EpicStorePopupWindow> _children = [];
    private readonly Func<string, Task<bool>> _handleLauncherRequest;
    private readonly ILogger _log;
    private readonly NativeWebView _webView;
    private bool _cancelledLauncherNavigation;

    public EpicStorePopupWindow(Uri uri, Func<string, Task<bool>> handleLauncherRequest, ILogger log)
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
        EmbeddedWebView.UseProfile(_webView, EpicLauncherProvider.ProviderId);
        _webView.NavigationStarted += OnNavigationStarted;
        _webView.NavigationCompleted += OnNavigationCompleted;
        _webView.NewWindowRequested += OnNewWindowRequested;
        Content = _webView;

        Closed += OnClosed;
    }

    private async void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (e.Request is { } navigationUri && EpicStoreLinks.IsLauncherRequest(navigationUri))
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
            _log.Warning("EpicStorePopupWindow: could not apply store integration: {ErrorType}", exception.GetType().Name);
        }
    }

    private void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Request is not { } uri) return;

        if (EpicStoreLinks.IsLauncherRequest(uri))
        {
            _ = _handleLauncherRequest(uri.ToString());
            return;
        }

        var child = new EpicStorePopupWindow(uri, _handleLauncherRequest, _log);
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
}
