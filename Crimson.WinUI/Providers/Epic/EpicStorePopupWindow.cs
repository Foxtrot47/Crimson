using Crimson.Resources;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Crimson.Utils;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Serilog;
using Windows.Graphics;

namespace Crimson.Providers.Epic;

internal sealed partial class EpicStorePopupWindow : Window
{
    private static readonly HashSet<EpicStorePopupWindow> s_openWindows = [];

    /// <summary>A reasonable size for a checkout/sign-in popup that doesn't specify its own dimensions.</summary>
    private static readonly SizeInt32 s_defaultSize = new(480, 760);

    private readonly CoreWebView2Environment _environment;
    private readonly Func<string, Task<bool>> _handleLauncherRequest;
    private readonly ILogger _log;
    private readonly Action<string> _observeNavigation;
    private readonly WebView2 _webView;

    private EpicStorePopupWindow(
        CoreWebView2Environment environment,
        ILogger log,
        Func<string, Task<bool>> handleLauncherRequest,
        Action<string> observeNavigation)
    {
        _environment = environment;
        _log = log;
        _handleLauncherRequest = handleLauncherRequest;
        _observeNavigation = observeNavigation;
        Title = UiStrings.EpicGamesStore;

        _webView = new WebView2();
        Content = _webView;
        Closed += OnClosed;
    }

    public CoreWebView2 CoreWebView2 => _webView.CoreWebView2 ??
        throw new InvalidOperationException("The popup WebView is not initialized");

    public static void CloseAll()
    {
        foreach (var window in new List<EpicStorePopupWindow>(s_openWindows))
            window.Close();
    }

    public static async Task<EpicStorePopupWindow> CreateAsync(
        CoreWebView2Environment environment,
        ILogger log,
        Func<string, Task<bool>> handleLauncherRequest,
        Action<string> observeNavigation,
        CoreWebView2WindowFeatures? features = null)
    {
        var window = new EpicStorePopupWindow(environment, log, handleLauncherRequest, observeNavigation);
        s_openWindows.Add(window);
        window.Resize(features);
        window.Activate();

        try
        {
            await WebViewEnvironmentFactory.WaitForLoadedAsync(window._webView);
            await window._webView.EnsureCoreWebView2Async(environment);
            if (window._webView.CoreWebView2 is null)
                throw new InvalidOperationException("Popup CoreWebView2 was null after initialization");

            await EpicStoreWebIntegration.ApplyAsync(window._webView.CoreWebView2);
            window._webView.CoreWebView2.NavigationStarting += window.NavigationStarting;
            window._webView.CoreWebView2.FrameNavigationStarting += window.NavigationStarting;
            window._webView.CoreWebView2.DownloadStarting += window.DownloadStarting;
            window._webView.CoreWebView2.NewWindowRequested += window.NewWindowRequested;
            window._webView.CoreWebView2.WindowCloseRequested += window.OnWindowCloseRequested;
            return window;
        }
        catch
        {
            window.Close();
            throw;
        }
    }

    private void Resize(CoreWebView2WindowFeatures? features)
    {
        var appWindow = AppWindow;
        appWindow.Resize(features is { HasSize: true } f
            ? new SizeInt32((int)f.Width, (int)f.Height)
            : s_defaultSize);
        if (features is { HasPosition: true } p)
            appWindow.Move(new PointInt32((int)p.Left, (int)p.Top));
    }

    private void OnWindowCloseRequested(object? sender, object args) => Close();

    private void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e) =>
        _observeNavigation(e.Uri);

    private async void DownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            if (await _handleLauncherRequest(e.DownloadOperation.Uri))
                e.Cancel = true;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "EpicStorePopupWindow: failed to handle a download request");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        e.Handled = true;

        try
        {
            if (await _handleLauncherRequest(e.Uri))
                return;

            var popup = await CreateAsync(_environment, _log, _handleLauncherRequest, _observeNavigation, e.WindowFeatures);
            e.NewWindow = popup.CoreWebView2;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "EpicStorePopupWindow: failed to open a nested popup");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        Closed -= OnClosed;
        if (_webView.CoreWebView2 is not null)
        {
            _webView.CoreWebView2.NavigationStarting -= NavigationStarting;
            _webView.CoreWebView2.FrameNavigationStarting -= NavigationStarting;
            _webView.CoreWebView2.DownloadStarting -= DownloadStarting;
            _webView.CoreWebView2.NewWindowRequested -= NewWindowRequested;
            _webView.CoreWebView2.WindowCloseRequested -= OnWindowCloseRequested;
        }

        _webView.Close();
        s_openWindows.Remove(this);
    }
}
