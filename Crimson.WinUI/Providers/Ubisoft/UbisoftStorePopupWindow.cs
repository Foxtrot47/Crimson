using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Crimson.Resources;
using Crimson.Utils;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Serilog;
using Windows.Graphics;

namespace Crimson.Providers.Ubisoft;

/// <summary>A popup the store page opens (checkout, sign-in redirects); shares the store's own profile.</summary>
internal sealed partial class UbisoftStorePopupWindow : Window
{
    private static readonly HashSet<UbisoftStorePopupWindow> s_openWindows = [];

    private readonly CoreWebView2Environment _environment;
    private readonly ILogger _log;
    private readonly WebView2 _webView;

    private UbisoftStorePopupWindow(CoreWebView2Environment environment, ILogger log)
    {
        _environment = environment;
        _log = log;
        Title = UiStrings.UbisoftStore;

        _webView = new WebView2();
        Content = _webView;
        Closed += OnClosed;
    }

    public CoreWebView2 CoreWebView2 => _webView.CoreWebView2 ??
        throw new InvalidOperationException("The popup WebView is not initialized");

    public static void CloseAll()
    {
        foreach (var window in new List<UbisoftStorePopupWindow>(s_openWindows))
            window.Close();
    }

    /// <summary>A reasonable size for a checkout/sign-in popup that doesn't specify its own dimensions.</summary>
    private static readonly SizeInt32 s_defaultSize = new(480, 760);

    public static async Task<UbisoftStorePopupWindow> CreateAsync(
        CoreWebView2Environment environment, ILogger log, CoreWebView2WindowFeatures? features = null)
    {
        var window = new UbisoftStorePopupWindow(environment, log);
        s_openWindows.Add(window);
        window.Resize(features);
        window.Activate();

        try
        {
            await WebViewEnvironmentFactory.WaitForLoadedAsync(window._webView);
            await window._webView.EnsureCoreWebView2Async(environment);
            if (window._webView.CoreWebView2 is null)
                throw new InvalidOperationException("Popup CoreWebView2 was null after initialization");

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

    private async void NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        e.Handled = true;

        try
        {
            var popup = await CreateAsync(_environment, _log, e.WindowFeatures);
            e.NewWindow = popup.CoreWebView2;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "UbisoftStorePopupWindow: failed to open a nested popup");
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
            _webView.CoreWebView2.NewWindowRequested -= NewWindowRequested;
            _webView.CoreWebView2.WindowCloseRequested -= OnWindowCloseRequested;
        }

        _webView.Close();
        s_openWindows.Remove(this);
    }
}
