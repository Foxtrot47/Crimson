using System;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Resources;
using Crimson.Providers;
using Crimson.Utils;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Providers.Ubisoft;

public sealed partial class UbisoftStorePage : Page, ILauncherStoreView
{
    private static readonly Uri StoreUri = new("https://store.ubisoft.com/");

    private readonly ILogger _log = App.GetService<ILogger>();
    private readonly UbisoftAuthentication _auth = App.GetService<UbisoftAuthentication>();
    private readonly UbisoftLibrary _library = App.GetService<UbisoftLibrary>();
    private Uri _targetUri = StoreUri;
    private CoreWebView2Environment? _environment;
    private WebView2? _storeWebView;

    public UbisoftStorePage()
    {
        InitializeComponent();
    }

    public bool TryGoBack()
    {
        if (_storeWebView?.CanGoBack != true)
            return false;

        _storeWebView.GoBack();
        return true;
    }

    public void Open(Uri uri)
    {
        if (!UbisoftStorePolicy.IsAllowedStoreUri(uri))
            return;

        _targetUri = uri;
        if (_storeWebView?.CoreWebView2 is not null)
            _storeWebView.Source = _targetUri;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        _auth.StatusChanged += OnAuthStatusChanged;
        _targetUri = e.Parameter is Uri uri && UbisoftStorePolicy.IsAllowedStoreUri(uri)
            ? uri
            : StoreUri;
        await InitializeWebViewAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _auth.StatusChanged -= OnAuthStatusChanged;
        // No confirmed way to tell a purchase apart from any other navigation on this storefront;
        // invalidating on the way out costs one extra ownership check instead of a stale library.
        _library.InvalidateCache();
        UbisoftStorePopupWindow.CloseAll();
        CloseWebView();
        base.OnNavigatedFrom(e);
    }

    private void OnAuthStatusChanged(AuthenticationStatus status)
    {
        if (status != AuthenticationStatus.LoggedOut)
            return;

        DispatcherQueue.TryEnqueue(async () =>
        {
            var webView = _storeWebView;
            if (webView?.CoreWebView2 is null)
                return;

            UbisoftStorePopupWindow.CloseAll();
            await UbisoftLoginPage.ClearProfileSessionDataAsync(webView.CoreWebView2, _log);
            if (ReferenceEquals(_storeWebView, webView) && webView.CoreWebView2 is not null)
                webView.Source = _targetUri;
        });
    }

    private async Task InitializeWebViewAsync()
    {
        if (_storeWebView is not null)
            return;

        ErrorPanel.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = true;

        var webView = new WebView2();
        WebViewHost.Children.Add(webView);
        _storeWebView = webView;

        try
        {
            await WebViewEnvironmentFactory.WaitForLoadedAsync(webView);
            if (!ReferenceEquals(_storeWebView, webView))
                return;

            var environment = await WebViewEnvironmentFactory.CreateAsync(UbisoftLauncherProvider.ProviderId);
            if (!ReferenceEquals(_storeWebView, webView))
                return;

            _environment = environment;
            await webView.EnsureCoreWebView2Async(environment);
            if (!ReferenceEquals(_storeWebView, webView))
                return;

            if (webView.CoreWebView2 is null)
                throw new InvalidOperationException("CoreWebView2 was null after initialization");

            if (_auth.AuthenticationStatus != AuthenticationStatus.LoggedIn)
            {
                await UbisoftLoginPage.ClearProfileSessionDataAsync(webView.CoreWebView2, _log);
                if (!ReferenceEquals(_storeWebView, webView))
                    return;
            }

            await UbisoftStoreWebIntegration.ApplyAsync(webView.CoreWebView2);
            webView.NavigationStarting += StoreNavigationStarting;
            webView.NavigationCompleted += StoreNavigationCompleted;
            webView.CoreWebView2.NewWindowRequested += StoreNewWindowRequested;
            webView.Source = _targetUri;
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_storeWebView, webView))
                return;

            _log.Error(ex, "UbisoftStorePage: failed to initialize the store WebView");
            ShowError(UiStrings.CheckYourConnectionAndWebView2RuntimeThenTryAgain);
        }
    }

    private void StoreNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
    {
        _log.Debug(
            "UbisoftStorePage: navigating to {Uri} (redirected={IsRedirected}, userInitiated={IsUserInitiated}, id={NavigationId})",
            SensitiveDataRedactor.UriWithoutQuery(e.Uri), e.IsRedirected, e.IsUserInitiated, e.NavigationId);
        LoadingRing.IsActive = true;
    }

    private void StoreNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        LoadingRing.IsActive = false;

        if (!e.IsSuccess)
        {
            _log.Warning("UbisoftStorePage: navigation failed with {WebErrorStatus}", e.WebErrorStatus);
            ShowError(UiStrings.TheUbisoftStoreDidNotFinishLoadingTryAgain);
        }
    }

    private async void StoreNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (_environment is null)
            return;

        var deferral = e.GetDeferral();
        e.Handled = true;

        try
        {
            var popup = await UbisoftStorePopupWindow.CreateAsync(_environment, _log, e.WindowFeatures);
            e.NewWindow = popup.CoreWebView2;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "UbisoftStorePage: failed to open an embedded popup");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        CloseWebView();
        await InitializeWebViewAsync();
    }

    private void ShowError(string message)
    {
        LoadingRing.IsActive = false;
        ErrorMessage.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void CloseWebView()
    {
        var webView = _storeWebView;
        if (webView is null)
            return;

        _storeWebView = null;
        _environment = null;
        webView.NavigationStarting -= StoreNavigationStarting;
        webView.NavigationCompleted -= StoreNavigationCompleted;

        if (webView.CoreWebView2 is not null)
            webView.CoreWebView2.NewWindowRequested -= StoreNewWindowRequested;

        webView.Close();
        WebViewHost.Children.Remove(webView);
    }
}
