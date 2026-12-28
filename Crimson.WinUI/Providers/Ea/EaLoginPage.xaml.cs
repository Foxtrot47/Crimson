using System;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Resources;
using Crimson.Utils;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Providers.Ea;

public sealed partial class EaLoginPage : Page, ILauncherSignInView
{
    private readonly EaAuthentication _auth = App.GetService<EaAuthentication>();
    private readonly ILogger _log = App.GetService<ILogger>();
    private CancellationTokenSource? _lifetime;
    private WebView2? _webView;
    private CoreWebView2Environment? _environment;
    private EaSignInRequest? _attempt;
    private bool _completing;
    public FrameworkElement Element => this;

    public EaLoginPage() => InitializeComponent();
    public async void InitializeSignIn()
    {
        CloseSignIn();
        _lifetime = new CancellationTokenSource();
        var ct = _lifetime.Token;
        try
        {
            LoadingRing.IsActive = true;
            await StartBrowserAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!ct.IsCancellationRequested) ShowError(error); }
        finally { if (!ct.IsCancellationRequested) LoadingRing.IsActive = false; }
    }
    private void Retry_Click(object sender, RoutedEventArgs e) => InitializeSignIn();

    private async Task StartBrowserAsync(CancellationToken ct)
    {
        ErrorPanel.Visibility = Visibility.Collapsed;
        _attempt = await _auth.BeginSignInAsync(ct);
        var webView = new WebView2();
        _webView = webView;
        WebViewHost.Children.Add(webView);
        await WebViewEnvironmentFactory.WaitForLoadedAsync(webView).WaitAsync(ct);
        var environment = await WebViewEnvironmentFactory.CreateAsync("ea");
        ct.ThrowIfCancellationRequested();
        await webView.EnsureCoreWebView2Async(environment);
        ct.ThrowIfCancellationRequested();
        _environment = environment;
        await ClearProfileAsync(webView.CoreWebView2);
        ct.ThrowIfCancellationRequested();
        webView.CoreWebView2.NavigationStarting += NavigationStarting;
        webView.CoreWebView2.NewWindowRequested += NewWindowRequested;
        webView.Source = _attempt.Uri;
    }
    private async void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!EaOAuth.IsRedirect(e.Uri))
        {
            EaBrowserPopup.BlockNonHttps(sender, e);
            return;
        }
        e.Cancel = true;
        if (_completing || _attempt is null || _lifetime is null) return;
        var ct = _lifetime.Token;
        _completing = true;
        try { await _auth.CompleteSignInAsync(_attempt, e.Uri, ct); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!ct.IsCancellationRequested) ShowError(error); }
        finally { if (!ct.IsCancellationRequested) _completing = false; }
    }
    private async void NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        e.Handled = true;
        try
        {
            if (_environment is null || _lifetime is null) return;
            e.NewWindow = await EaBrowserPopup.CreateAsync(_environment, e.WindowFeatures, _log, _lifetime.Token, NavigationStarting);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _log.Warning("EA login popup failed ({ErrorType})", error.GetType().Name); }
        finally { deferral.Complete(); }
    }
    internal static async Task ClearProfileAsync(CoreWebView2 webView)
    {
        webView.CookieManager.DeleteAllCookies();
        await webView.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.Cookies | CoreWebView2BrowsingDataKinds.AllDomStorage);
    }
    private void ShowError(Exception error)
    {
        _log.Warning("EA sign-in failed ({ErrorType})", error.GetType().Name);
        if (_lifetime?.IsCancellationRequested != false) return;
        ErrorMessage.Text = UiStrings.EaSignInFailed;
        ErrorPanel.Visibility = Visibility.Visible;
    }
    public void CloseSignIn()
    {
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _attempt = null;
        EaBrowserPopup.CloseAll();
        if (_webView?.CoreWebView2 is { } core)
        {
            core.NavigationStarting -= NavigationStarting;
            core.NewWindowRequested -= NewWindowRequested;
        }
        _webView?.Close();
        WebViewHost.Children.Clear();
        _webView = null; _environment = null;
        _completing = false;
    }
}
