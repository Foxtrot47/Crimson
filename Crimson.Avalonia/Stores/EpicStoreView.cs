using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Resources;
using Serilog;

namespace Crimson.Avalonia.Stores;

public sealed class EpicStoreView : UserControl, IStoreView
{
    private readonly EpicLibraryManager _libraryManager = CrimsonServices.Get<EpicLibraryManager>();
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private readonly List<EpicStorePopupWindow> _popups = [];
    private bool _cancelledLauncherNavigation;

    public EpicStoreView()
    {
        Browser = new StoreBrowser { Title = UiStrings.TheEpicGamesStoreCouldNotBeOpened };
        Content = Browser;
        EmbeddedWebView.UseProfile(Browser.WebView, EpicLauncherProvider.ProviderId);
        Browser.WebView.NavigationStarted += OnNavigationStarted;
        Browser.WebView.NavigationCompleted += OnNavigationCompleted;
        Browser.WebView.NewWindowRequested += OnNewWindowRequested;
    }

    public StoreBrowser Browser { get; }

    public void Open(Uri uri)
    {
        if (EpicEndpointPolicy.IsAllowedStoreUri(uri)) Browser.Navigate(uri);
    }

    public void Close()
    {
        foreach (var popup in _popups.ToArray())
            popup.Close();
        _popups.Clear();
    }

    private async void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (e.Request is { } uri && EpicStoreLinks.IsLauncherRequest(uri))
        {
            _cancelledLauncherNavigation = true;
            e.Cancel = true;
            await HandleLauncherRequestAsync(uri.ToString());
            return;
        }

        Browser.IsLoading = true;
    }

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (_cancelledLauncherNavigation)
        {
            _cancelledLauncherNavigation = false;
            return;
        }

        Browser.IsLoading = false;

        if (!e.IsSuccess)
        {
            _log.Warning("EpicStoreView: navigation failed");
            Browser.ShowError(UiStrings.TheEpicGamesStoreDidNotFinishLoadingTryAgain);
            return;
        }

        try
        {
            await Browser.WebView.InvokeScript(StoreWebScript.Script);
        }
        catch (Exception exception)
        {
            _log.Warning("EpicStoreView: could not apply store integration: {ErrorType}", exception.GetType().Name);
        }
    }

    private async void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Request is not { } uri) return;

        if (EpicStoreLinks.IsLauncherRequest(uri))
        {
            await HandleLauncherRequestAsync(uri.ToString());
            return;
        }

        var popup = new EpicStorePopupWindow(uri, HandleLauncherRequestAsync, _log);
        popup.Closed += (_, _) => _popups.Remove(popup);
        _popups.Add(popup);
        popup.Show();
    }

    private async Task<bool> HandleLauncherRequestAsync(string rawUri)
    {
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) || !EpicStoreLinks.IsLauncherRequest(uri))
            return false;

        var catalogItemId = uri.Scheme.Equals("com.epicgames.launcher", StringComparison.OrdinalIgnoreCase)
            ? EpicStoreLinks.GetQueryParameter(uri, "catalogItemId")
            : null;
        var sandboxId = EpicStoreLinks.GetQueryParameter(uri, "sandboxId");
        var productSlug = EpicStoreLinks.GetProductSlug(Browser.WebView.Source);

        Browser.IsLoading = true;
        try
        {
            _libraryManager.InvalidateCache();
            var games = await _libraryManager.GetLibraryData();
            var game = games.FirstOrDefault(candidate =>
                (catalogItemId is not null &&
                 string.Equals(candidate.AssetInfos?.Windows?.CatalogItemId, catalogItemId, StringComparison.OrdinalIgnoreCase) &&
                 (sandboxId is null || string.Equals(candidate.AssetInfos?.Windows?.Namespace, sandboxId, StringComparison.OrdinalIgnoreCase))) ||
                (productSlug is not null &&
                 string.Equals(candidate.Metadata?.CustomAttributes?.ComEpicgamesAppProductSlug?.Value, productSlug, StringComparison.OrdinalIgnoreCase)));

            Browser.IsLoading = false;
            if (TopLevel.GetTopLevel(this) is MainWindow window)
            {
                if (game is not null)
                    window.NavigateToGame(new GameId(EpicLauncherProvider.ProviderId, game.AppName).ToString());
                else
                    window.NavigateToLibrary();
            }
        }
        catch (Exception exception)
        {
            Browser.IsLoading = false;
            _log.Error(exception, "EpicStoreView: failed to handle an Epic launcher request");
            Browser.ShowError(UiStrings.YourLibraryCouldNotBeRefreshedTryAgain);
        }

        return true;
    }
}
