using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Resources;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Avalonia.Stores;

public sealed class EpicStoreView : UserControl, IStoreView
{
    private readonly EpicLibraryManager _library = CrimsonServices.Get<EpicLibraryManager>();
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private readonly StoreLibraryRefreshPolicy _refreshPolicy = new();
    private readonly StoreWebSession _session;
    private CoreWebView2? _core;
    private Uri? _target;
    private bool _ready;

    public EpicStoreView()
    {
        Browser = new StoreBrowser { Title = UiStrings.TheEpicGamesStoreCouldNotBeOpened, IsLoading = true };
        Content = Browser;
        _session = new StoreWebSession(EpicLauncherProvider.ProviderId, UiStrings.EpicGamesStore, StoreWebScript.Script, _log)
        {
            Navigating = _refreshPolicy.ObserveNavigation,
            IsLauncherLink = EpicStoreLinks.IsLauncherRequest,
            OpenLauncherLink = OpenRequestedGameAsync
        };
        EmbeddedWebView.UseProfile(Browser.WebView, EpicLauncherProvider.ProviderId);
        Browser.WebView.AdapterCreated += OnAdapterCreated;
    }

    public StoreBrowser Browser { get; }

    public void Open(Uri uri)
    {
        if (!EpicEndpointPolicy.IsAllowedStoreUri(uri)) return;
        _target = uri;
        if (_ready) Browser.Navigate(uri);
    }

    public void Close()
    {
        // Only a visit to checkout can have changed what the person owns.
        if (_refreshPolicy.OwnershipMayHaveChanged) _library.InvalidateCache();
        _session.ClosePopups();
        if (_core is null) return;
        _core.NavigationStarting -= OnNavigationStarting;
        _core.NavigationCompleted -= OnNavigationCompleted;
        _session.Detach(_core);
        _core = null;
    }

    private async void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        try
        {
            _core = EmbeddedWebView.GetCore(e);
            _core.NavigationStarting += OnNavigationStarting;
            _core.NavigationCompleted += OnNavigationCompleted;
            await _session.AttachAsync(_core);
            if (_core is null) return;
            _ready = true;
            if (_target is not null) Browser.Navigate(_target);
        }
        catch (Exception exception)
        {
            _log.Error(exception, "EpicStoreView: failed to initialise the store page");
            Browser.ShowError(UiStrings.CheckYourConnectionAndWebView2RuntimeThenTryAgain);
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e) => Browser.IsLoading = true;

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        // A launcher link was handed over, or another address replaced this one; whoever did that owns the state.
        if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;

        Browser.IsLoading = false;
        if (e.IsSuccess) return;

        _log.Warning("EpicStoreView: navigation failed with {WebErrorStatus}", e.WebErrorStatus);
        Browser.ShowError(UiStrings.TheEpicGamesStoreDidNotFinishLoadingTryAgain);
    }

    /// <summary>The store asked Epic's launcher to open a game: shows it here, or the library when it is not owned.</summary>
    private async Task OpenRequestedGameAsync(string rawUri)
    {
        var uri = new Uri(rawUri);
        var catalogItemId = uri.Scheme.Equals("com.epicgames.launcher", StringComparison.OrdinalIgnoreCase)
            ? EpicStoreLinks.GetQueryParameter(uri, "catalogItemId")
            : null;
        var sandboxId = EpicStoreLinks.GetQueryParameter(uri, "sandboxId");
        var productSlug = EpicStoreLinks.GetProductSlug(Browser.WebView.Source);

        Browser.IsLoading = true;
        try
        {
            var revision = _refreshPolicy.Revision;
            _library.InvalidateCache();
            var games = await _library.GetLibraryData();
            _refreshPolicy.MarkOwnershipRefreshed(revision);
            var game = games.FirstOrDefault(candidate =>
                MatchesCatalogItem(candidate, catalogItemId, sandboxId) || MatchesProductSlug(candidate, productSlug));

            Browser.IsLoading = false;
            if (TopLevel.GetTopLevel(this) is not MainWindow window) return;
            if (game is not null)
                window.NavigateToGame(new GameId(EpicLauncherProvider.ProviderId, game.AppName).ToString());
            else
                window.NavigateToLibrary();
        }
        catch (Exception exception)
        {
            _log.Error(exception, "EpicStoreView: failed to handle an Epic launcher request");
            Browser.ShowError(UiStrings.YourLibraryCouldNotBeRefreshedTryAgain);
        }
    }

    private static bool MatchesCatalogItem(Game game, string? catalogItemId, string? sandboxId) =>
        catalogItemId is not null && game.AssetInfos?.Windows is { } asset &&
        string.Equals(asset.CatalogItemId, catalogItemId, StringComparison.OrdinalIgnoreCase) &&
        (sandboxId is null || string.Equals(asset.Namespace, sandboxId, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesProductSlug(Game game, string? productSlug) =>
        productSlug is not null && string.Equals(
            game.Metadata?.CustomAttributes?.ComEpicgamesAppProductSlug?.Value, productSlug, StringComparison.OrdinalIgnoreCase);
}
