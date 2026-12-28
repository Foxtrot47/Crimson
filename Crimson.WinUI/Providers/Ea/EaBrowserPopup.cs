using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Utils;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Serilog;
using Windows.Foundation;
using Windows.Graphics;

namespace Crimson.Providers.Ea;

internal sealed partial class EaBrowserPopup : Window
{
    private static readonly HashSet<EaBrowserPopup> s_openWindows = [];
    /// <summary>A reasonable size for a sign-in or checkout popup that doesn't specify its own dimensions.</summary>
    private static readonly SizeInt32 s_defaultSize = new(480, 760);
    private readonly WebView2 _webView = new();
    private bool _closed;
    private EaBrowserPopup(CoreWebView2WindowFeatures? features)
    {
        Title = "EA";
        Content = _webView;
        AppWindow.Resize(features is { HasSize: true } size ? new SizeInt32((int)size.Width, (int)size.Height) : s_defaultSize);
        if (features is { HasPosition: true } position) AppWindow.Move(new PointInt32((int)position.Left, (int)position.Top));
        Closed += (_, _) =>
        {
            _closed = true;
            _webView.Close();
            s_openWindows.Remove(this);
        };
    }
    public static async Task<CoreWebView2> CreateAsync(CoreWebView2Environment environment, CoreWebView2WindowFeatures? features,
        ILogger log, CancellationToken ct,
        TypedEventHandler<CoreWebView2, CoreWebView2NavigationStartingEventArgs>? navigation = null)
    {
        var window = new EaBrowserPopup(features);
        s_openWindows.Add(window);
        try
        {
            window.Activate();
            await WebViewEnvironmentFactory.WaitForLoadedAsync(window._webView).WaitAsync(ct);
            await window._webView.EnsureCoreWebView2Async(environment);
            ct.ThrowIfCancellationRequested();
            if (window._closed) throw new OperationCanceledException();
            var core = window._webView.CoreWebView2;
            core.WindowCloseRequested += (_, _) => window.Close();
            core.NavigationStarting += navigation ?? BlockNonHttps;
            core.NewWindowRequested += async (_, args) =>
            {
                args.Handled = true;
                var deferral = args.GetDeferral();
                try { args.NewWindow = await CreateAsync(environment, args.WindowFeatures, log, ct, navigation); }
                catch (OperationCanceledException) { }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    log.Warning("EA nested popup failed ({ErrorType})", error.GetType().Name);
                }
                finally { deferral.Complete(); }
            };
            return core;
        }
        catch { if (!window._closed) window.Close(); throw; }
    }
    internal static void BlockNonHttps(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) e.Cancel = true;
    }
    public static void CloseAll()
    {
        foreach (var window in new List<EaBrowserPopup>(s_openWindows)) window.Close();
    }
}
