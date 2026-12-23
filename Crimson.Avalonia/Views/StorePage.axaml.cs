using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Crimson.Avalonia.Services;
using Crimson.Core;
using Crimson.Interfaces;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Resources;
using Serilog;

namespace Crimson.Avalonia.Views;

public partial class StorePage : UserControl, INavigationAware
{
    private static readonly Uri StoreUri = new("https://store.epicgames.com/");

    private readonly EpicLibraryManager _libraryManager = CrimsonServices.Get<EpicLibraryManager>();
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private readonly List<StorePopupWindow> _popups = [];
    private Uri _targetUri = StoreUri;
    private bool _cancelledLauncherNavigation;
    private bool _initialized;

    public StorePage()
    {
        InitializeComponent();

        WebView.EnvironmentRequested += OnEnvironmentRequested;
        WebView.NavigationStarted += OnNavigationStarted;
        WebView.NavigationCompleted += OnNavigationCompleted;
        WebView.NewWindowRequested += OnNewWindowRequested;
    }

    public Task OnNavigatedTo(object parameter)
    {
        _targetUri = parameter is Uri uri && EpicEndpointPolicy.IsAllowedStoreUri(uri)
            ? uri
            : StoreUri;

        if (_initialized)
        {
            WebView.Source = _targetUri;
        }
        else
        {
            _initialized = true;
            WebView.Source = _targetUri;
        }

        return Task.CompletedTask;
    }

    public void OnNavigatedFrom()
    {
        foreach (var popup in _popups.ToArray())
            popup.Close();
        _popups.Clear();
    }

    public bool TryGoBack()
    {
        if (!WebView.CanGoBack) return false;
        WebView.GoBack();
        return true;
    }

    public void Open(Uri uri)
    {
        if (!EpicEndpointPolicy.IsAllowedStoreUri(uri)) return;
        _targetUri = uri;
        WebView.Source = uri;
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        if (e is WindowsWebView2EnvironmentRequestedEventArgs windows)
            windows.UserDataFolder = AppPaths.WebViewData;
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

        LoadingBar.IsVisible = true;
        ErrorPanel.IsVisible = false;
    }

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (_cancelledLauncherNavigation)
        {
            _cancelledLauncherNavigation = false;
            return;
        }

        LoadingBar.IsVisible = false;

        if (!e.IsSuccess)
        {
            _log.Warning("StorePage: navigation failed");
            ShowError(UiStrings.TheEpicGamesStoreDidNotFinishLoadingTryAgain);
            return;
        }

        try
        {
            await WebView.InvokeScript(StoreWebScript.Script);
        }
        catch (Exception exception)
        {
            _log.Warning("StorePage: could not apply store integration: {ErrorType}", exception.GetType().Name);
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

        var popup = new StorePopupWindow(uri, HandleLauncherRequestAsync, _log);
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
        var productSlug = EpicStoreLinks.GetProductSlug(WebView.Source);

        LoadingBar.IsVisible = true;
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

            LoadingBar.IsVisible = false;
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
            LoadingBar.IsVisible = false;
            _log.Error(exception, "StorePage: failed to handle an Epic launcher request");
            ShowError(UiStrings.YourLibraryCouldNotBeRefreshedTryAgain);
        }

        return true;
    }

    private void RetryButton_Click(object? sender, RoutedEventArgs e)
    {
        ErrorPanel.IsVisible = false;
        WebView.Source = _targetUri;
    }

    private void ShowError(string message)
    {
        LoadingBar.IsVisible = false;
        ErrorMessage.Text = message;
        ErrorPanel.IsVisible = true;
    }
}
