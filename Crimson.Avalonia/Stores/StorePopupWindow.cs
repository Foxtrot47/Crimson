using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;

namespace Crimson.Avalonia.Stores;

/// <summary>A window a store page opened, for checkout or a linked-account sign-in.</summary>
internal sealed class StorePopupWindow : Window
{
    private readonly TaskCompletionSource<CoreWebView2> _ready = new();
    private readonly NativeWebView _webView = new();
    private readonly StoreWebSession _session;
    private CoreWebView2? _core;

    public StorePopupWindow(StoreWebSession session, CoreWebView2WindowFeatures features)
    {
        _session = session;
        Title = session.Title;
        Width = features.HasSize ? features.Width : 480;
        Height = features.HasSize ? features.Height : 760;
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Crimson.Avalonia/Assets/Crimson.ico")));
        if (features.HasPosition)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint((int)features.Left, (int)features.Top);
        }

        EmbeddedWebView.UseProfile(_webView, session.ProviderId);
        _webView.AdapterCreated += OnAdapterCreated;
        Content = _webView;
        Closed += OnClosed;
    }

    /// <summary>The browser once it can take over the requested page.</summary>
    public Task<CoreWebView2> Ready => _ready.Task;

    private async void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        try
        {
            var core = _core = EmbeddedWebView.GetCore(e);
            core.WindowCloseRequested += OnWindowCloseRequested;
            await _session.AttachAsync(core);
            _ready.TrySetResult(core);
        }
        catch (Exception exception)
        {
            _ready.TrySetException(exception);
        }
    }

    private void OnWindowCloseRequested(object? sender, object e) => Close();

    private void OnClosed(object? sender, EventArgs e)
    {
        _ready.TrySetCanceled();
        if (_core is not null)
        {
            _core.WindowCloseRequested -= OnWindowCloseRequested;
            _session.Detach(_core);
            _core = null;
        }

        Content = null;
    }
}
