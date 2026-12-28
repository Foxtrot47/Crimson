using System;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Utils;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Providers.Ea;

public sealed partial class EaStorePage : Page, ILauncherStoreView
{
    private readonly EaAuthentication _auth = App.GetService<EaAuthentication>();
    private readonly EaCatalog _catalog = App.GetService<EaCatalog>();
    private readonly ILogger _log = App.GetService<ILogger>();
    private WebView2? _webView;
    private CoreWebView2Environment? _environment;
    private CancellationTokenSource? _lifetime;
    private Uri _target = EaStore.Home;
    public EaStorePage() => InitializeComponent();
    public bool TryGoBack()
    {
        if (_webView?.CanGoBack != true) return false;
        _webView.GoBack();
        return true;
    }
    public void Open(Uri uri)
    {
        if (!EaContentPolicy.IsStoreUri(uri)) return;
        _target = uri;
        if (_webView?.CoreWebView2 is not null) _webView.Source = uri;
    }
    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        _auth.StatusChanged += AuthChanged;
        if (e.Parameter is Uri uri && EaContentPolicy.IsStoreUri(uri)) _target = uri;
        await InitializeAsync();
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _auth.StatusChanged -= AuthChanged;
        _catalog.Invalidate();
        CloseBrowser();
        base.OnNavigatedFrom(e);
    }
    private async Task InitializeAsync()
    {
        CloseBrowser();
        _lifetime = new CancellationTokenSource();
        var ct = _lifetime.Token;
        ErrorPanel.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = true;
        var webView = new WebView2();
        _webView = webView;
        WebViewHost.Children.Add(webView);
        try
        {
            await WebViewEnvironmentFactory.WaitForLoadedAsync(webView).WaitAsync(ct);
            var environment = await WebViewEnvironmentFactory.CreateAsync("ea");
            ct.ThrowIfCancellationRequested();
            await webView.EnsureCoreWebView2Async(environment);
            ct.ThrowIfCancellationRequested();
            _environment = environment;
            if (_auth.AuthenticationStatus != AuthenticationStatus.LoggedIn) await EaLoginPage.ClearProfileAsync(webView.CoreWebView2);
            ct.ThrowIfCancellationRequested();
            webView.CoreWebView2.NavigationStarting += EaBrowserPopup.BlockNonHttps;
            webView.CoreWebView2.NavigationCompleted += (_, args) =>
            {
                if (ct.IsCancellationRequested) return;
                LoadingRing.IsActive = false;
                // A blocked link or a newer click cancels a navigation; the page itself is fine.
                if (args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                ErrorPanel.Visibility = args.IsSuccess ? Visibility.Collapsed : Visibility.Visible;
            };
            webView.CoreWebView2.NewWindowRequested += NewWindowRequested;
            webView.Source = _target;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            _log.Warning("EA store could not open ({ErrorType})", error.GetType().Name);
            if (!ct.IsCancellationRequested) { ErrorPanel.Visibility = Visibility.Visible; LoadingRing.IsActive = false; }
        }
    }
    private async void NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        var deferral = e.GetDeferral();
        try
        {
            if (_environment is not null && _lifetime is not null)
                e.NewWindow = await EaBrowserPopup.CreateAsync(_environment, e.WindowFeatures, _log, _lifetime.Token);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { _log.Warning("EA store popup failed ({ErrorType})", error.GetType().Name); }
        finally { deferral.Complete(); }
    }
    private void AuthChanged(AuthenticationStatus status)
    {
        if (status != AuthenticationStatus.LoggedOut) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_lifetime is not null) await InitializeAsync();
        });
    }
    private async void Retry_Click(object sender, RoutedEventArgs e) => await InitializeAsync();
    private void CloseBrowser()
    {
        _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime = null;
        EaBrowserPopup.CloseAll();
        _webView?.Close(); _webView = null; _environment = null;
        WebViewHost.Children.Clear();
    }
}
