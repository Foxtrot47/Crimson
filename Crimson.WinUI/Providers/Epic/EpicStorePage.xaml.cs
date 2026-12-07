using Crimson.Resources;
using System;
using System.Linq;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Views;
using Crimson.Utils;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Providers.Epic;

public sealed partial class EpicStorePage : Page, ILauncherStoreView
{
    private static readonly Uri StoreUri = new("https://store.epicgames.com/");

    private readonly ILogger _log = App.GetService<ILogger>();
    private readonly EpicLibraryManager _libraryManager = App.GetService<EpicLibraryManager>();
    private bool _cancelledLauncherNavigation;
    private Uri _targetUri = StoreUri;
    private CoreWebView2Environment? _environment;
    private WebView2? _storeWebView;
    private readonly StoreLibraryRefreshPolicy _refreshPolicy = new();

    public EpicStorePage()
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
        if (!EpicEndpointPolicy.IsAllowedStoreUri(uri))
            return;

        _targetUri = uri;
        if (_storeWebView?.CoreWebView2 is not null)
            _storeWebView.Source = _targetUri;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        _targetUri = e.Parameter is Uri uri && EpicEndpointPolicy.IsAllowedStoreUri(uri)
            ? uri
            : StoreUri;
        await InitializeWebViewAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        if (_refreshPolicy.OwnershipMayHaveChanged)
            _libraryManager.InvalidateCache();
        EpicStorePopupWindow.CloseAll();
        CloseWebView();
        base.OnNavigatedFrom(e);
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

            var environment = await WebViewEnvironmentFactory.CreateAsync(EpicLauncherProvider.ProviderId);
            if (!ReferenceEquals(_storeWebView, webView))
                return;

            _environment = environment;
            await webView.EnsureCoreWebView2Async(environment);
            if (!ReferenceEquals(_storeWebView, webView))
                return;

            if (webView.CoreWebView2 is null)
                throw new InvalidOperationException("CoreWebView2 was null after initialization");

            await EpicStoreWebIntegration.ApplyAsync(webView.CoreWebView2);
            webView.NavigationStarting += StoreNavigationStarting;
            webView.CoreWebView2.FrameNavigationStarting += StoreFrameNavigationStarting;
            webView.NavigationCompleted += StoreNavigationCompleted;
            webView.CoreWebView2.DownloadStarting += StoreDownloadStarting;
            webView.CoreWebView2.NewWindowRequested += StoreNewWindowRequested;
            webView.Source = _targetUri;
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_storeWebView, webView))
                return;

            _log.Error(ex, "EpicStorePage: failed to initialize the store WebView");
            ShowError(UiStrings.CheckYourConnectionAndWebView2RuntimeThenTryAgain);
        }
    }

    private async void StoreNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
    {
        _refreshPolicy.ObserveNavigation(e.Uri);
        if (IsLauncherRequest(e.Uri))
        {
            _cancelledLauncherNavigation = true;
            e.Cancel = true;
            await HandleLauncherRequestAsync(e.Uri);
            return;
        }

        LoadingRing.IsActive = true;
        ErrorPanel.Visibility = Visibility.Collapsed;
    }

    private void StoreFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e) =>
        _refreshPolicy.ObserveNavigation(e.Uri);

    private void StoreNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_cancelledLauncherNavigation)
        {
            _cancelledLauncherNavigation = false;
            return;
        }

        LoadingRing.IsActive = false;

        if (!e.IsSuccess)
        {
            _log.Warning("EpicStorePage: navigation failed with {WebErrorStatus}", e.WebErrorStatus);
            ShowError(UiStrings.TheEpicGamesStoreDidNotFinishLoadingTryAgain);
        }
    }

    private async void StoreDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (!IsLauncherRequest(e.DownloadOperation.Uri))
            return;

        e.Cancel = true;
        await HandleLauncherRequestAsync(e.DownloadOperation.Uri);
    }

    private async void StoreNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        e.Handled = true;

        try
        {
            if (await HandleLauncherRequestAsync(e.Uri) || _environment is null)
                return;

            var popup = await EpicStorePopupWindow.CreateAsync(
                _environment, _log, HandleLauncherRequestAsync, _refreshPolicy.ObserveNavigation, e.WindowFeatures);
            e.NewWindow = popup.CoreWebView2;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "EpicStorePage: failed to open an embedded popup");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task<bool> HandleLauncherRequestAsync(string rawUri)
    {
        if (!TryParseLauncherRequest(rawUri, _storeWebView?.Source, out var request))
            return false;

        LoadingRing.IsActive = true;
        try
        {
            var game = await FindRequestedGameAsync(request);
            LoadingRing.IsActive = false;
            NavigateToRequestedGame(game);
        }
        catch (Exception ex)
        {
            LoadingRing.IsActive = false;
            _log.Error(ex, "EpicStorePage: failed to open an Epic launcher request");
            ShowError(UiStrings.YourLibraryCouldNotBeRefreshedTryAgain);
        }

        return true;
    }

    private static bool TryParseLauncherRequest(string rawUri, Uri? storeSource, out LauncherRequest request)
    {
        request = default;
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) || !IsLauncherRequest(uri))
            return false;

        var catalogItemId = IsEpicLauncherScheme(uri) ? GetQueryParameter(uri, "catalogItemId") : null;
        request = new LauncherRequest(catalogItemId, GetQueryParameter(uri, "sandboxId"), GetProductSlug(storeSource));
        return true;
    }

    private async Task<Game?> FindRequestedGameAsync(LauncherRequest request)
    {
        var revision = _refreshPolicy.Revision;
        _libraryManager.InvalidateCache();
        var games = await _libraryManager.GetLibraryData();
        _refreshPolicy.MarkOwnershipRefreshed(revision);
        return games.FirstOrDefault(candidate => MatchesRequest(candidate, request));
    }

    private void NavigateToRequestedGame(Game? game)
    {
        if (game is null)
        {
            Frame.Navigate(typeof(LibraryPage));
            return;
        }

        Frame.Navigate(typeof(GameInfoPage), new GameId(EpicLauncherProvider.ProviderId, game.AppName).ToString());
    }

    private static bool MatchesRequest(Game candidate, LauncherRequest request) =>
        MatchesCatalogItem(candidate, request) || MatchesProductSlug(candidate, request);

    private static bool MatchesCatalogItem(Game candidate, LauncherRequest request) =>
        request.CatalogItemId is not null &&
        string.Equals(candidate.AssetInfos?.Windows?.CatalogItemId, request.CatalogItemId, StringComparison.OrdinalIgnoreCase) &&
        (request.SandboxId is null ||
         string.Equals(candidate.AssetInfos?.Windows?.Namespace, request.SandboxId, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesProductSlug(Game candidate, LauncherRequest request) =>
        request.ProductSlug is not null &&
        string.Equals(candidate.Metadata?.CustomAttributes?.ComEpicgamesAppProductSlug?.Value, request.ProductSlug,
            StringComparison.OrdinalIgnoreCase);

    private static bool IsEpicLauncherScheme(Uri uri) =>
        uri.Scheme.Equals("com.epicgames.launcher", StringComparison.OrdinalIgnoreCase);

    private static bool IsLauncherRequest(string rawUri)
    {
        return Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) && IsLauncherRequest(uri);
    }

    private static bool IsLauncherRequest(Uri uri)
    {
        if (uri.Scheme.Equals("com.epicgames.launcher", StringComparison.OrdinalIgnoreCase))
            return true;

        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               uri.Host.EndsWith(".ol.epicgames.com", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.Contains("/launcher/api/installer/download/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetQueryParameter(Uri uri, string name)
    {
        foreach (var parameter in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = parameter.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]).Equals(name, StringComparison.OrdinalIgnoreCase))
                return parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        }

        return null;
    }

    private static string? GetProductSlug(Uri? uri)
    {
        if (uri is null)
            return null;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("p", StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(segments[i + 1]);
        }

        return null;
    }

    internal static Uri CreateSearchUri(string query) => EpicStoreLinks.CreateSearchUri(query);

    internal static Uri CreateProductUri(string productSlug) => EpicStoreLinks.CreateProductUri(productSlug);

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
        {
            webView.CoreWebView2.FrameNavigationStarting -= StoreFrameNavigationStarting;
            webView.CoreWebView2.DownloadStarting -= StoreDownloadStarting;
            webView.CoreWebView2.NewWindowRequested -= StoreNewWindowRequested;
        }

        webView.Close();
        WebViewHost.Children.Remove(webView);
    }

    private readonly record struct LauncherRequest(string? CatalogItemId, string? SandboxId, string? ProductSlug);
}
