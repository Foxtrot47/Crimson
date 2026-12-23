using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Crimson.Providers.Ubisoft;
using Crimson.Resources;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Avalonia.Stores;

/// <summary>
/// A window Ubisoft's pages open for checkout or a linked-account sign-in. The page keeps talking to its
/// opener, so the popup must become the requested window itself, not a second browser at the same address.
/// </summary>
internal sealed class UbisoftPopupWindow : Window
{
    private static readonly HashSet<UbisoftPopupWindow> OpenWindows = [];

    private readonly TaskCompletionSource<CoreWebView2> _ready = new();
    private readonly NativeWebView _webView = new();
    private readonly ILogger _log;
    private CoreWebView2? _core;

    private UbisoftPopupWindow(ILogger log, CoreWebView2WindowFeatures features)
    {
        _log = log;
        Title = UiStrings.UbisoftStore;
        Width = features.HasSize ? features.Width : 480;
        Height = features.HasSize ? features.Height : 760;
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Crimson.Avalonia/Assets/Crimson.ico")));
        if (features.HasPosition)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint((int)features.Left, (int)features.Top);
        }

        EmbeddedWebView.UseProfile(_webView, UbisoftLauncherProvider.ProviderId);
        _webView.AdapterCreated += OnAdapterCreated;
        Content = _webView;
        Closed += OnClosed;
    }

    public static void CloseAll()
    {
        foreach (var window in new List<UbisoftPopupWindow>(OpenWindows))
            window.Close();
    }

    /// <summary>Handles a page's new-window request for any Ubisoft browser.</summary>
    public static async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        e.Handled = true;
        var log = Services.CrimsonServices.Get<ILogger>();
        UbisoftPopupWindow? window = null;
        try
        {
            window = new UbisoftPopupWindow(log, e.WindowFeatures);
            OpenWindows.Add(window);
            window.Show();
            e.NewWindow = await window._ready.Task;
        }
        catch (Exception exception)
        {
            log.Error(exception, "Ubisoft: failed to open an embedded popup");
            window?.Close();
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        try
        {
            _core = EmbeddedWebView.GetCore(e);
            _core.NewWindowRequested += OnNewWindowRequested;
            _core.WindowCloseRequested += OnWindowCloseRequested;
            _ready.TrySetResult(_core);
        }
        catch (Exception exception)
        {
            _ready.TrySetException(exception);
        }
    }

    private void OnWindowCloseRequested(object? sender, object e) => Close();

    private void OnClosed(object? sender, EventArgs e)
    {
        OpenWindows.Remove(this);
        _ready.TrySetCanceled();
        if (_core is not null)
        {
            _core.NewWindowRequested -= OnNewWindowRequested;
            _core.WindowCloseRequested -= OnWindowCloseRequested;
            _core = null;
        }

        Content = null;
    }
}
