using Crimson.Resources;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Updates;
using Crimson.Views;
using Crimson.Utils;
using H.NotifyIcon;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Serilog;

namespace Crimson.Views;

/// <summary>
///     Main Window
/// </summary>
public sealed partial class MainWindow : Window
{
    private const int GameIconBoxHeight = 36;

    private static readonly string[] ProgressBackgroundKeys =
    [
        "NavigationViewItemBackground",
        "NavigationViewItemBackgroundPointerOver",
        "NavigationViewItemBackgroundPressed",
        "NavigationViewItemBackgroundSelected",
        "NavigationViewItemBackgroundSelectedPointerOver",
        "NavigationViewItemBackgroundSelectedPressed"
    ];

    private const string GameNavTagPrefix = "game:";
    private const string StoreNavTagPrefix = "store:";

    private Crimson.Controls.EpicImportDialog? _epicImportDialog;
    private Crimson.Controls.GameImportDialog? _gameImportDialog;
    private ILogger _log = App.GetService<ILogger>();
    private readonly SettingsManager _settingsManager;
    private readonly LauncherAuthentication _authManager;
    private readonly LauncherInstaller _installManager;
    private readonly LauncherLibrary _libraryManager;
    private readonly LauncherRegistry _launchers;
    private readonly LauncherStores _stores;
    private readonly LauncherFrontendRegistry _frontends;
    private Crimson.Controls.SignInDialog? _signInDialog;
    private string? _signInProviderId;
    private readonly OperationErrorPresenter _operationErrors;
    private readonly CloudSaveConflictPresenter _cloudSaveConflicts;
    private readonly ElevationNoticePresenter _elevationNotice;
    private readonly WindowSizeConstraints _windowSizeConstraints;
    private readonly NotificationService _notifications;
    private readonly UpdateService _updates;
    private readonly IArtworkCache _artworkCache;

    private List<LauncherGame> _libraryCache = new();
    private CancellationTokenSource? _storeSearchCancellation;
    private ObservableCollection<SearchSuggestion> _searchSuggestions = [];
    private string? _currentGameAppName;

    private List<(string AppName, string AppTitle, InstallState? Status)> _installedMenuSnapshot = [];
    private string? _installedMenuActiveAppName;

    private readonly Dictionary<string, GameNavEntry> _gameNavEntries = new(StringComparer.Ordinal);
    private OperationSnapshot? _activeInstall;
    private string? _decoratedAppName;
    private DownloadSummary? _lastDownloadSummary;
    private CompositionEllipseGeometry? _downloadRingGeometry;
    private ShapeVisual? _downloadRingVisual;
    private CompositionColorBrush? _downloadRingBrush;
    private bool _downloadRingSpinning;

    private sealed class GameNavEntry
    {
        public required NavigationViewItem Item { get; init; }
        public required string Title { get; init; }
        public required Button PlayButton { get; init; }
        public required StackPanel StatusPanel { get; init; }
        public required FontIcon ActionIcon { get; init; }
        public required TextBlock ProgressText { get; init; }
        public required LinearGradientBrush? ProgressBrush { get; init; }
        public required bool CanLaunch { get; init; }
    }

    private bool _windowClosed;
    private Type? _pendingNavigationPageType;

    public MainWindow()
    {
        InitializeComponent();
        ContentFrame.CacheSize = 3;
        SetWindowIcon();

        _settingsManager = App.GetService<SettingsManager>();
        _settingsManager.AcrylicChanged += AcrylicPreferenceChanged;
        ApplyBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        _windowSizeConstraints = new WindowSizeConstraints(WinRT.Interop.WindowNative.GetWindowHandle(this), _log);
        GlobalSearchBox.Loaded += (_, _) => UpdateTitleBarInteractiveRegion();
        GlobalSearchBox.SizeChanged += (_, _) => UpdateTitleBarInteractiveRegion();

        _authManager = App.GetService<LauncherAuthentication>();
        _installManager = App.GetService<LauncherInstaller>();
        _libraryManager = App.GetService<LauncherLibrary>();
        _launchers = App.GetService<LauncherRegistry>();
        _stores = App.GetService<LauncherStores>();
        _frontends = App.GetService<LauncherFrontendRegistry>();
        BuildStoreMenu();
        _notifications = App.GetService<NotificationService>();
        _artworkCache = App.GetService<IArtworkCache>();
        Notifications.Bind(_notifications);
        _log = App.GetService<ILogger>();
        _operationErrors = new OperationErrorPresenter(ContentFrame, _installManager, _libraryManager,
            App.GetService<DialogCoordinator>(), _log);
        _cloudSaveConflicts = new CloudSaveConflictPresenter(ContentFrame,
            App.GetService<IEnumerable<ICloudSaveConflictSource>>(),
            _libraryManager, App.GetService<DialogCoordinator>(), _log, () => Visible, EnsureVisible);
        _elevationNotice = new ElevationNoticePresenter(ContentFrame, App.GetService<ElevationNotice>(), _log,
            () => Visible, EnsureVisible);
        Closed += Window_Closed;
        ContentFrame.NavigationFailed += ContentFrame_NavigationFailed;

        _libraryManager.LibraryUpdated += LibraryUpdatedHandler;
        _libraryManager.GamesAdded += GamesAddedHandler;
        _libraryManager.GameStatusUpdated += GameStatusUpdatedHandler;
        _libraryManager.GameFailed += ShowLaunchFailure;
        CurrentDownload.SummaryChanged += OnDownloadSummaryChanged;
        _installManager.OperationUpdated += OperationUpdatedHandler;
        _authManager.StatusChanged += AccountStatusChanged;
        _authManager.SignInRequested += SignInRequested;
        _updates = App.GetService<UpdateService>();
        _updates.UpdateFound += UpdateFoundHandler;
        _updates.DownloadStarted += UpdateDownloadStartedHandler;
        _updates.DownloadCompleted += UpdateDownloadCompletedHandler;
        _updates.DownloadFailed += UpdateDownloadFailedHandler;
        DownloadsNavItem.Resources["NavigationViewItemOnLeftIconBoxHeight"] = 32d;
        DownloadIcon.Loaded += (_, _) => InitializeDownloadRing();
        DownloadIcon.ActualThemeChanged += (_, _) => UpdateDownloadRing();
        // The shell opens on the library; navigation must not wait for an account status change.
        ShowLibrary();
        CurrentDownload.PublishCurrentSummary();
        _activeInstall = _installManager.CurrentOperation is { IsActive: true } operation ? operation : null;
        RebuildInstalledMenu();


    }

    private void EnsureVisible()
    {
        if (!Visible) this.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
    }

    private void SetWindowIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Crimson.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);
        else
            _log.Warning("Window icon was not found at {IconPath}", iconPath);
    }

    private void NavControl_BackRequested(NavigationView sender,
    NavigationViewBackRequestedEventArgs args)
    {
        // Don't go back if the nav pane is overlayed.
        if (NavControl.IsPaneOpen &&
            NavControl.DisplayMode is NavigationViewDisplayMode.Compact or NavigationViewDisplayMode.Minimal)
            return;

        if (ContentFrame.Content is StorePage storePage && storePage.TryGoBack())
            return;

        if (ContentFrame.CanGoBack)
            ContentFrame.GoBack();
    }

    private void UpdateTitleBarInteractiveRegion()
    {
        if (!ExtendsContentIntoTitleBar || GlobalSearchBox.XamlRoot is null)
            return;

        var inputSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        if (GlobalSearchBox.Visibility != Visibility.Visible ||
            GlobalSearchBox.ActualWidth <= 0 ||
            GlobalSearchBox.ActualHeight <= 0)
        {
            inputSource.SetRegionRects(NonClientRegionKind.Passthrough, []);
            return;
        }

        var scale = GlobalSearchBox.XamlRoot.RasterizationScale;
        var bounds = GlobalSearchBox.TransformToVisual(null).TransformBounds(
            new Windows.Foundation.Rect(0, 0, GlobalSearchBox.ActualWidth, GlobalSearchBox.ActualHeight));
        inputSource.SetRegionRects(
            NonClientRegionKind.Passthrough,
            [new Windows.Graphics.RectInt32(
                (int)Math.Round(bounds.X * scale),
                (int)Math.Round(bounds.Y * scale),
                (int)Math.Round(bounds.Width * scale),
                (int)Math.Round(bounds.Height * scale))]);
    }

    private void GlobalSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            BeginSearch(sender.Text);
    }

    private void BeginSearch(string value)
    {
        CancelStoreSearch();

        var query = NormalizeSearchQuery(value);
        var shouldSearchStore = query.Length >= 2;
        UpdateSearchSuggestions(query, showStoreLoading: shouldSearchStore);
        if (!shouldSearchStore)
            return;

        var cancellationSource = new CancellationTokenSource();
        _storeSearchCancellation = cancellationSource;
        _ = LoadStoreSearchSuggestionsAsync(query, cancellationSource);
    }

    private async Task LoadStoreSearchSuggestionsAsync(
        string query,
        CancellationTokenSource cancellationSource)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationSource.Token);
            Show(await _stores.SearchStore(query, cancellationSource.Token, found => Show(found, isLoading: true)));
        }
        catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_storeSearchCancellation, cancellationSource))
                _storeSearchCancellation = null;
            cancellationSource.Dispose();
        }

        // The box's text is no guide to whether this search is current: arrowing through the list puts a title in it.
        void Show(IReadOnlyList<StoreProduct> results, bool isLoading = false)
        {
            if (ReferenceEquals(_storeSearchCancellation, cancellationSource)) AddStoreSuggestions(results, isLoading);
        }
    }

    private void GlobalSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is SearchSuggestion { IsLoading: true })
            return;

        var query = NormalizeSearchQuery(args.QueryText);
        if (query.Length == 0)
            return;

        var suggestion = args.ChosenSuggestion as SearchSuggestion
                         ?? GetLocalSearchSuggestions(query).FirstOrDefault()
                         ?? CreateStoreSearchSuggestion(query);

        ClearGlobalSearch();
        if (suggestion.AppName is not null)
        {
            NavigateToGame(suggestion.AppName, new EntranceNavigationTransitionInfo());
            return;
        }

        if (suggestion.StoreTarget is not null)
            NavigateToStore(suggestion.StoreTarget);
        else if (_stores.HasStores)
            NavigateToStore(new StoreDestination(_stores.Providers[0].Id,
                _stores.Providers[0].Store!.CreateSearchUri(suggestion.StoreQuery!)));
    }

    private void UpdateSearchSuggestions(string query, bool showStoreLoading)
    {
        if (query.Length == 0)
        {
            GlobalSearchBox.ItemsSource = null;
            return;
        }

        var suggestions = GetLocalSearchSuggestions(query);
        if (showStoreLoading)
        {
            for (var i = 0; i < 3; i++)
                suggestions.Add(CreateStoreLoadingSuggestion());
        }

        suggestions.Add(CreateStoreSearchSuggestion(query));
        GlobalSearchBox.ItemsSource = _searchSuggestions = new ObservableCollection<SearchSuggestion>(suggestions);
    }

    /// <summary>Adds the results not shown yet below the others, in place, so the open list keeps its position.</summary>
    private void AddStoreSuggestions(IReadOnlyList<StoreProduct> results, bool isLoading)
    {
        if (!isLoading)
        {
            foreach (var placeholder in _searchSuggestions.Where(suggestion => suggestion.IsLoading).ToArray())
                _searchSuggestions.Remove(placeholder);
        }

        // Only the placeholders and the "search stores" row come after the results.
        var index = _searchSuggestions.Count - 1 - _searchSuggestions.Count(suggestion => suggestion.IsLoading);
        foreach (var result in results.Skip(_searchSuggestions.Count(suggestion => suggestion.StoreTarget is not null)))
        {
            _searchSuggestions.Insert(index++, new SearchSuggestion
            {
                DisplayText = result.Title,
                Subtitle = _stores.DisplayName(result.ProviderId),
                StoreTarget = _stores.ProductDestination(result),
                Thumbnail = CreateSearchThumbnail(result.ImageUrl, result.ProviderId)
            });
        }
    }

    private List<SearchSuggestion> GetLocalSearchSuggestions(string query)
    {
        return _libraryCache
            .Where(game => !game.IsDlc())
            .Where(game =>
                (game.AppTitle?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                game.AppName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(game => game.AppTitle?.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) == true ? 0 : 1)
            .ThenBy(game => game.AppTitle, StringComparer.CurrentCultureIgnoreCase)
            .Take(5)
            .Select(game => new SearchSuggestion
            {
                DisplayText = string.IsNullOrWhiteSpace(game.AppTitle) ? game.AppName : game.AppTitle,
                Subtitle = $"{UiStrings.InYourLibrary} · {_launchers.Get(game.Id.ProviderId).DisplayName}",
                AppName = game.AppName,
                Thumbnail = CreateSearchThumbnail(game)
            })
            .ToList();
    }

    private ImageSource? CreateSearchThumbnail(LauncherGame game) =>
        CreateSearchThumbnail(game.CoverImageUrl ?? game.LandscapeImageUrl, game.Id.ProviderId);

    private ImageSource? CreateSearchThumbnail(string? url, string? providerId = null)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (providerId is not null)
        {
            var policy = App.GetServices<IProviderContentPolicy>()
                .FirstOrDefault(candidate => candidate.ProviderId == providerId);
            if (policy is null || !policy.AllowsArtworkUri(url)) return null;
        }

        // Owned games reuse cached Library artwork instead of downloading on every keystroke.
        var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelHeight = 84 };
        _ = CachedImageLoader.LoadAsync(bitmap, url, _artworkCache, DispatcherQueue);
        return bitmap;
    }


    private static SearchSuggestion CreateStoreLoadingSuggestion() => new()
    {
        DisplayText = string.Empty,
        Subtitle = string.Empty,
        IsLoading = true,
        SkeletonVisibility = Visibility.Visible
    };

    private static SearchSuggestion CreateStoreSearchSuggestion(string query) => new()
    {
        DisplayText = UiStrings.Format(UiStrings.SearchStoresForQueryFormat, query),
        Subtitle = UiStrings.ViewAllStoreResults,
        StoreQuery = query,
        IconGlyph = "\uE719"
    };

    internal void OpenLibraryFromTray()
    {
        if (!ShowForTrayNavigation()) return;
        _currentGameAppName = null;
        NavControl.SelectedItem = NavControl.MenuItems[0];
        NavControl_Navigate(typeof(LibraryPage), new EntranceNavigationTransitionInfo());
    }

    internal void OpenStoreFromTray()
    {
        if (!ShowForTrayNavigation()) return;
        _currentGameAppName = null;
        NavControl.SelectedItem = StoreNavItem;
        NavControl_Navigate(typeof(StorePage), new EntranceNavigationTransitionInfo());
    }

    private bool ShowForTrayNavigation()
    {
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        if (!Visible)
        {
            var wasMaximized = presenter?.State == OverlappedPresenterState.Maximized;
            this.Show();
            if (wasMaximized) presenter!.Maximize();
        }
        if (presenter?.State == OverlappedPresenterState.Minimized) presenter.Restore();
        Activate();
        return _authManager.Accounts.Any(account => account.IsConnected);
    }

    internal void LaunchFromTray(string appName)
    {
        var id = GameId.Parse(appName);
        if (_launchers.Get(id.ProviderId).Authentication.AuthenticationStatus != AuthenticationStatus.LoggedIn) return;
        var game = _libraryManager.GetGameInfo(id.ToString());
        if (game is not null) LaunchGame(id.ToString(), game.AppTitle);
    }

    // The provider owns the destination; the shell only routes it to the hosting page.
    internal void NavigateToStore(StoreDestination destination)
    {
        NavControl.SelectedItem = NavControl.MenuItems.OfType<NavigationViewItem>()
            .FirstOrDefault(item => item.Tag as string == StoreNavTagPrefix + destination.ProviderId) ?? StoreNavItem;
        if (ContentFrame.Content is StorePage storePage)
        {
            storePage.Open(destination);
            return;
        }

        _currentGameAppName = null;
        ContentFrame.Navigate(typeof(StorePage), destination, new EntranceNavigationTransitionInfo());
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
    {
        if (Equals(_pendingNavigationPageType, e.SourcePageType))
            _pendingNavigationPageType = null;
        if (e.Content is LibraryPage)
        {
            ContentScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            ContentScroller.VerticalScrollMode = ScrollMode.Disabled;
            ContentScroller.VerticalContentAlignment = VerticalAlignment.Stretch;
            ContentScroller.ChangeView(null, 0, null, true);
            return;
        }
        ContentScroller.ClearValue(ScrollViewer.VerticalScrollBarVisibilityProperty);
        ContentScroller.ClearValue(ScrollViewer.VerticalScrollModeProperty);
        ContentScroller.ClearValue(ScrollViewer.VerticalContentAlignmentProperty);
    }

    internal async Task ShowEpicImportAsync()
    {
        if (_launchers.Get(Crimson.Providers.Epic.EpicLauncherProvider.ProviderId).Authentication.AuthenticationStatus
            != AuthenticationStatus.LoggedIn || _epicImportDialog is not null) return;
        Crimson.Controls.EpicImportDialog? dialog = null;
        try
        {
            if (ContentFrame.Content is LibraryPage libraryPage) libraryPage.ViewModel.ActionErrorMessage = string.Empty;
            dialog = new Crimson.Controls.EpicImportDialog { XamlRoot = Content.XamlRoot };
            _epicImportDialog = dialog;
            await dialog.ShowPickerAsync();
        }
        catch (Exception error)
        {
            _log.Error("Epic import dialog failed: {ErrorType}", error.GetType().Name);
            if (ContentFrame.Content is LibraryPage libraryPage)
                libraryPage.ViewModel.ActionErrorMessage = UiStrings.Format(UiStrings.MessageSuggestionFormat,
                    UiStrings.TheEpicImportWindowCouldNotBeOpened, UiStrings.TryAgainOrRestartCrimson);
            _installManager.ReportPreparationFailure(string.Empty, ActionType.Import, new OperationFailure(
                OperationFailureKind.Unknown, "epic_import_dialog_failed", UiStrings.TheEpicImportWindowCouldNotBeOpened,
                UiStrings.TryAgainOrRestartCrimson, false));
        }
        finally
        {
            dialog?.ClosePicker();
            _epicImportDialog = null;
        }
    }

    internal async Task ShowGameImportAsync(string providerId)
    {
        if (_launchers.Get(providerId).Authentication.AuthenticationStatus != AuthenticationStatus.LoggedIn ||
            _gameImportDialog is not null || !_installManager.SupportsImport(providerId)) return;
        Crimson.Controls.GameImportDialog? dialog = null;
        try
        {
            if (ContentFrame.Content is LibraryPage libraryPage) libraryPage.ViewModel.ActionErrorMessage = string.Empty;
            dialog = new Crimson.Controls.GameImportDialog { XamlRoot = Content.XamlRoot };
            _gameImportDialog = dialog;
            await dialog.ShowPickerAsync(providerId);
        }
        catch (Exception error)
        {
            _log.Error("Import dialog failed: {ErrorType}", error.GetType().Name);
            if (ContentFrame.Content is LibraryPage libraryPage)
                libraryPage.ViewModel.ActionErrorMessage = UiStrings.Format(UiStrings.MessageSuggestionFormat,
                    UiStrings.TheImportWindowCouldNotBeOpened, UiStrings.TryAgainOrRestartCrimson);
            _installManager.ReportPreparationFailure(string.Empty, ActionType.Import, new OperationFailure(
                OperationFailureKind.Unknown, "import_dialog_failed", UiStrings.TheImportWindowCouldNotBeOpened,
                UiStrings.TryAgainOrRestartCrimson, false));
        }
        finally
        {
            dialog?.ClosePicker();
            _gameImportDialog = null;
        }
    }

    private void ClearGlobalSearch()
    {
        CancelStoreSearch();
        GlobalSearchBox.Text = string.Empty;
        GlobalSearchBox.ItemsSource = null;
    }

    private static string NormalizeSearchQuery(string value)
    {
        var query = value.Trim();
        return query.Length > 100 ? query[..100] : query;
    }

    private void CancelStoreSearch()
    {
        var cancellationSource = _storeSearchCancellation;
        _storeSearchCancellation = null;
        cancellationSource?.Cancel();
    }

    private void NavControl_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked == true)
        {
            NavControl_Navigate(typeof(SettingsPage), args.RecommendedNavigationTransitionInfo);
            return;
        }

        if (args.InvokedItemContainer?.Tag is not string tag || tag.Length == 0)
            return;

        if (tag.StartsWith(GameNavTagPrefix, StringComparison.Ordinal))
        {
            NavigateToGame(tag[GameNavTagPrefix.Length..], args.RecommendedNavigationTransitionInfo);
            return;
        }

        if (tag.StartsWith(StoreNavTagPrefix, StringComparison.Ordinal))
        {
            if (_launchers.Get(tag[StoreNavTagPrefix.Length..]).Store is { } store)
                NavigateToStore(new StoreDestination(tag[StoreNavTagPrefix.Length..], store.HomeUri));
            return;
        }

        switch (tag)
        {
            case "Crimson.Views.LibraryPage":
                NavControl_Navigate(typeof(LibraryPage), args.RecommendedNavigationTransitionInfo);
                break;
            case "Crimson.Views.StorePage":
                NavControl_Navigate(typeof(StorePage), args.RecommendedNavigationTransitionInfo);
                break;
            case "Crimson.Views.DownloadsPage":
                NavControl_Navigate(typeof(DownloadsPage), args.RecommendedNavigationTransitionInfo);
                break;
        }
    }

    private void NavigateToGame(string appName, NavigationTransitionInfo transitionInfo)
    {
        if (Equals(ContentFrame.CurrentSourcePageType, typeof(GameInfoPage)) &&
            string.Equals(_currentGameAppName, appName, StringComparison.Ordinal))
            return;

        _currentGameAppName = appName;
        ContentFrame.Navigate(typeof(GameInfoPage), appName, transitionInfo);
    }

    private void LibraryUpdatedHandler(IEnumerable<LauncherGame> games)
    {
        if (games == null) return;
        var snapshot = games.ToList();
        DispatcherQueue.TryEnqueue(() =>
        {
            _libraryCache = snapshot;
            RebuildInstalledMenu();
            if (!string.IsNullOrWhiteSpace(GlobalSearchBox.Text))
                BeginSearch(GlobalSearchBox.Text);
        });
    }

    private void GamesAddedHandler(IReadOnlyList<LauncherGame> games)
    {
        var accountGeneration = _libraryManager.AccountGeneration;
        var notification = LibraryNotification.ForAddedGames(games);
        if (notification is null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (accountGeneration == _libraryManager.AccountGeneration)
                _notifications.Show(notification);
        });
    }

    private void GameStatusUpdatedHandler(LauncherGame game)
    {
        if (game == null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            var index = _libraryCache.FindIndex(cached =>
                string.Equals(cached.AppName, game.AppName, StringComparison.Ordinal));
            if (index >= 0)
                _libraryCache[index] = game;
            else
                _libraryCache.Add(game);

            RebuildInstalledMenu();
        });
    }

    private void RefreshTrayMenu()
    {
        var games = _libraryCache.Where(game => !game.IsDlc() && IsPaneListed(game, null)).ToList();
        TrayIconView.UpdateInstalledGames(games, _authManager.Accounts.Any(account => account.IsConnected),
            appName => _installManager.GetActiveOperationForGame(appName) is not null);
    }

    /// <summary>
    /// One store opens from the generic item; two or more need their own, since it alone cannot say
    /// which store it would open. Available regardless of sign-in: browsing does not need an account.
    /// </summary>
    private void BuildStoreMenu()
    {
        for (var i = NavControl.MenuItems.Count - 1; i >= 0; i--)
        {
            if (NavControl.MenuItems[i] is NavigationViewItem { Tag: string tag } &&
                tag.StartsWith(StoreNavTagPrefix, StringComparison.Ordinal))
                NavControl.MenuItems.RemoveAt(i);
        }

        var providers = _stores.Providers;
        if (providers.Count < 2)
        {
            StoreNavItem.Visibility = providers.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        StoreNavItem.Visibility = Visibility.Collapsed;
        var insertAt = NavControl.MenuItems.IndexOf(StoreNavItem) + 1;
        foreach (var provider in providers)
            NavControl.MenuItems.Insert(insertAt++, CreateStoreNavItem(provider));
    }

    private NavigationViewItem CreateStoreNavItem(ILauncherProvider provider)
    {
        var frontend = _frontends.Get(provider.Id);
        return new NavigationViewItem
        {
            Content = provider.Store!.DisplayName,
            Tag = StoreNavTagPrefix + provider.Id,
            Icon = string.IsNullOrWhiteSpace(frontend.StoreLogo)
                ? new SymbolIcon(Symbol.Shop)
                : new ImageIcon { Source = new BitmapImage(new Uri(frontend.StoreLogo)) }
        };
    }

    private void RebuildInstalledMenu(bool force = false)
    {
        RefreshTrayMenu();
        var activeAppName = GetDisplayedGameAppName(_activeInstall);
        var installed = _libraryCache
            .Where(game => !game.IsDlc())
            .Where(game => IsPaneListed(game, activeAppName))
            .OrderBy(game => game.AppTitle, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var snapshot = installed
            .Select(game => (game.AppName, game.AppTitle, game.LocalAppState?.InstallStatus))
            .ToList();
        if (!force && snapshot.SequenceEqual(_installedMenuSnapshot) &&
            string.Equals(activeAppName, _installedMenuActiveAppName, StringComparison.Ordinal))
            return;
        _installedMenuSnapshot = snapshot;
        _installedMenuActiveAppName = activeAppName;
        _gameNavEntries.Clear();

        for (var i = NavControl.MenuItems.Count - 1; i >= 0; i--)
        {
            if (NavControl.MenuItems[i] is NavigationViewItem { Tag: string tag } &&
                tag.StartsWith(GameNavTagPrefix, StringComparison.Ordinal))
                NavControl.MenuItems.RemoveAt(i);
        }

        foreach (var game in installed)
            NavControl.MenuItems.Add(CreateInstalledGameItem(game));

        ApplyInstallVisual(_activeInstall);
    }

    // Mirrors EpicLibraryManager.IsSidebarListed: a running or broken game stays installed.
    private static bool IsPaneListed(LauncherGame game, string? activeAppName) =>
        string.Equals(game.AppName, activeAppName, StringComparison.Ordinal) ||
        game.LocalAppState?.InstallStatus is InstallState.Installed or InstallState.NeedUpdate
            or InstallState.Broken or InstallState.Playing
            or InstallState.Installing or InstallState.InstallationPaused
            or InstallState.Updating or InstallState.UpdatingPaused
            or InstallState.Repairing;

    private NavigationViewItem CreateInstalledGameItem(LauncherGame game)
    {
        var appName = game.AppName;
        var title = string.IsNullOrWhiteSpace(game.AppTitle) ? appName : game.AppTitle;
        var canLaunch = game.LocalAppState?.InstallStatus is InstallState.Installed or InstallState.NeedUpdate;
        var isActive = string.Equals(appName, _activeInstall?.AppName, StringComparison.Ordinal);

        var titleBlock = new TextBlock
        {
            Text = title,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap
        };
        Grid.SetColumn(titleBlock, 0);

        var actionIcon = new FontIcon { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var progressText = new TextBlock
        {
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        var statusPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        statusPanel.Children.Add(actionIcon);
        statusPanel.Children.Add(progressText);
        Grid.SetColumn(statusPanel, 1);

        var playButton = new Button
        {
            Content = new FontIcon { Glyph = "\uE768", FontSize = 12 },
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = canLaunch ? Visibility.Visible : Visibility.Collapsed,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0)
        };
        ToolTipService.SetToolTip(playButton, UiStrings.Format(UiStrings.PlayGameFormat, title));
        playButton.Click += (_, _) => LaunchGame(appName, title);
        playButton.Tapped += (_, e) => e.Handled = true;
        Grid.SetColumn(playButton, 2);

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.Children.Add(titleBlock);
        layout.Children.Add(statusPanel);
        layout.Children.Add(playButton);

        var progressBrush = isActive ? CreateProgressBrush() : null;

        var item = new NavigationViewItem
        {
            Content = layout,
            Tag = GameNavTagPrefix + appName,
            Icon = CreateGameIcon(game)
        };
        item.Resources["NavigationViewItemOnLeftIconBoxHeight"] = (double)GameIconBoxHeight;
        if (progressBrush is not null)
        {
            item.Background = progressBrush;
            foreach (var key in ProgressBackgroundKeys)
                item.Resources[key] = progressBrush;
        }

        ToolTipService.SetToolTip(item, title);

        _gameNavEntries[appName] = new GameNavEntry
        {
            Item = item,
            Title = title,
            PlayButton = playButton,
            StatusPanel = statusPanel,
            ActionIcon = actionIcon,
            ProgressText = progressText,
            ProgressBrush = progressBrush,
            CanLaunch = canLaunch
        };
        return item;
    }

    private void OperationUpdatedHandler(OperationSnapshot operation)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var current = _installManager.CurrentOperation;
            _activeInstall = current is { IsActive: true }
                ? current
                : operation.IsActive ? operation : null;
            RebuildInstalledMenu();
            ApplyInstallVisual(_activeInstall);
        });
    }

    private void ApplyInstallVisual(OperationSnapshot? operation)
    {
        var activeAppName = GetDisplayedGameAppName(operation);

        if (!string.Equals(_decoratedAppName, activeAppName, StringComparison.Ordinal))
        {
            if (_decoratedAppName is not null &&
                _gameNavEntries.TryGetValue(_decoratedAppName, out var previous))
                ResetEntry(previous);
            _decoratedAppName = activeAppName;
        }

        if (activeAppName is null || !_gameNavEntries.TryGetValue(activeAppName, out var target))
            return;

        var presentation = OperationPresenter.Present(operation!);
        var percent = presentation.ProgressPercentage;

        target.PlayButton.Visibility = Visibility.Collapsed;
        target.StatusPanel.Visibility = Visibility.Visible;
        target.ActionIcon.Glyph = GetActionGlyph(operation!.Action, operation.Status);
        target.ProgressText.Text = GetCompactStatus(operation, presentation);

        SetProgressFill(target.ProgressBrush, presentation.IsIndeterminate ? 0 : percent);
        ToolTipService.SetToolTip(target.Item,
            UiStrings.Format(UiStrings.GameOperationFormat, target.Title, presentation.Headline.ToLowerInvariant()));
    }

    private string? GetDisplayedGameAppName(OperationSnapshot? operation) =>
        operation is { IsActive: true }
            ? _libraryManager.GetBaseGameAppName(operation.AppName)
            : null;

    private static void ResetEntry(GameNavEntry entry)
    {
        entry.StatusPanel.Visibility = Visibility.Collapsed;
        entry.PlayButton.Visibility = entry.CanLaunch ? Visibility.Visible : Visibility.Collapsed;
        SetProgressFill(entry.ProgressBrush, 0);
        ToolTipService.SetToolTip(entry.Item, entry.Title);
    }

    private static string GetCompactStatus(
        OperationSnapshot operation,
        OperationPresentation presentation)
    {
        if (OperationPresenter.IsRetryingTransfer(operation)) return UiStrings.Retrying;
        if (!presentation.IsIndeterminate)
            return UiStrings.Format(UiStrings.ProgressPercentFormat, presentation.ProgressPercentage);

        return operation.Status == ActionStatus.Cancelling
            ? UiStrings.Cancelling
            : GetPhaseStatus(operation.Phase);
    }

    private static string GetPhaseStatus(OperationPhase phase) => phase switch
    {
        OperationPhase.Queued => UiStrings.Queued,
        OperationPhase.Preparing => UiStrings.Preparing,
        OperationPhase.Verifying => UiStrings.Verifying,
        OperationPhase.Uninstalling => UiStrings.Removing,
        OperationPhase.Importing => UiStrings.Importing,
        OperationPhase.Moving => UiStrings.Moving,
        OperationPhase.Finalizing => UiStrings.Finishing,
        _ => UiStrings.Working
    };

    private static string GetActionGlyph(ActionType action, ActionStatus status) => status switch
    {
        ActionStatus.Paused => "\uE769",
        ActionStatus.Cancelling => "\uE711",
        _ => action switch
        {
            ActionType.Install => "\uE896",
            ActionType.Update => "\uE895",
            ActionType.Repair or ActionType.Verify => "\uE90F",
            ActionType.Uninstall => "\uE74D",
            ActionType.Move => "\uE8DE",
            ActionType.Import => "\uE8B5",
            _ => "\uE896"
        }
    };

    private static LinearGradientBrush CreateProgressBrush()
    {
        var fill = GetSelectionFillColor();
        var lead = Windows.UI.Color.FromArgb((byte)Math.Min(255, fill.A * 2), fill.R, fill.G, fill.B);

        var brush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0.5),
            EndPoint = new Windows.Foundation.Point(1, 0.5)
        };
        brush.GradientStops.Add(new GradientStop { Offset = 0, Color = lead });
        brush.GradientStops.Add(new GradientStop { Offset = 0, Color = fill });
        brush.GradientStops.Add(new GradientStop { Offset = 0, Color = Microsoft.UI.Colors.Transparent });
        brush.GradientStops.Add(new GradientStop { Offset = 1, Color = Microsoft.UI.Colors.Transparent });
        return brush;
    }

    private static Windows.UI.Color GetSelectionFillColor() =>
        Application.Current.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out var value) &&
        value is SolidColorBrush brush
            ? brush.Color
            : Windows.UI.Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF);

    private static void SetProgressFill(LinearGradientBrush? brush, int percent)
    {
        if (brush is null) return;
        var offset = Math.Clamp(percent / 100d, 0d, 1d);
        brush.GradientStops[1].Offset = offset;
        brush.GradientStops[2].Offset = offset;
    }

    private IconElement? CreateGameIcon(LauncherGame game)
    {
        var url = game.CoverImageUrl ?? game.LandscapeImageUrl;

        if (string.IsNullOrEmpty(url)) return null;

        var bitmap = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Logical,
            DecodePixelHeight = GameIconBoxHeight * 2
        };
        // Same image as the Library card, so it is usually already on disk and works offline.
        _ = CachedImageLoader.LoadAsync(bitmap, url, _artworkCache, DispatcherQueue);

        return new ImageIcon { Source = bitmap, Width = GameIconBoxHeight, Height = GameIconBoxHeight };
    }

    private void LaunchGame(string appName, string title)
    {
        if (_installManager.GetActiveOperationForGame(appName) is not null)
        {
            _log.Information("MainWindow: Launch blocked while an operation is active for {AppName}", appName);
            return;
        }

        _log.Information("MainWindow: Launching {Title} ({AppName}) from the navigation pane", title, appName);
        _ = LaunchAndReportAsync(appName);
    }

    private async Task LaunchAndReportAsync(string appName)
    {
        try
        {
            if (await Task.Run(() => _libraryManager.LaunchApp(appName))) return;
            if (_libraryManager.LastLaunchError is { Length: > 0 } reason) ShowLaunchFailure(appName, reason);
        }
        catch (Exception error)
        {
            _log.Warning("MainWindow: launching {AppName} failed ({ErrorType})", appName, error.GetType().Name);
        }
    }

    private void UpdateFoundHandler(UpdateRelease release) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_windowClosed) return;
        _notifications.Show(new AppNotification(
            UiStrings.UpdateAvailable,
            UiStrings.Format(UiStrings.UpdateAvailableNotificationFormat, release.Version),
            NotificationSeverity.Information));
    });

    private void UpdateDownloadStartedHandler(UpdateRelease release) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_windowClosed) return;
        _notifications.Show(new AppNotification(
            UiStrings.UpdateNotificationTitle,
            UiStrings.Format(UiStrings.UpdateDownloadStartedFormat, release.Version),
            NotificationSeverity.Information));
    });

    private void UpdateDownloadCompletedHandler(UpdateRelease release) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_windowClosed) return;
        _notifications.Show(new AppNotification(
            UiStrings.UpdateNotificationTitle,
            UiStrings.Format(UiStrings.UpdateDownloadedFormat, release.Version),
            NotificationSeverity.Success), TimeSpan.FromSeconds(12));
    });

    private void UpdateDownloadFailedHandler(UpdateFailure failure) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_windowClosed) return;
        _notifications.Show(new AppNotification(
            UiStrings.UpdateFailedTitle,
            failure == UpdateFailure.Verification ? UiStrings.UpdateVerificationFailed : UiStrings.UpdateDownloadFailed,
            NotificationSeverity.Warning));
    });

    internal void ShowUpdateFailure() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_windowClosed) return;
        _notifications.Show(new AppNotification(
            UiStrings.UpdateFailedTitle, UiStrings.UpdateRolledBack, NotificationSeverity.Warning));
    });

    /// <summary>Closes Crimson completely, bypassing close-to-tray, so the update helper can replace its files.</summary>
    internal void ExitApplication() => TrayIconView.ExitApplicationCommand.Execute(null);

    /// <summary>Shows a launch or later runtime failure the same way the game page does, from any page or the tray.</summary>
    internal void ShowLaunchFailure(string appName, string reason) => DispatcherQueue.TryEnqueue(() =>
    {
        EnsureVisible();
        if (Content is FrameworkElement { XamlRoot: null } root)
        {
            // A shortcut launch can fail before the window content has loaded.
            void OnContentLoaded(object sender, RoutedEventArgs e)
            {
                root.Loaded -= OnContentLoaded;
                _ = ShowLaunchFailureDialogAsync(appName, reason);
            }
            root.Loaded += OnContentLoaded;
            return;
        }
        _ = ShowLaunchFailureDialogAsync(appName, reason);
    });

    private async Task ShowLaunchFailureDialogAsync(string appName, string reason)
    {
        try
        {
            var title = _libraryManager.CachedGames.FirstOrDefault(game =>
                string.Equals(game.AppName, appName, StringComparison.Ordinal))?.AppTitle;
            var dialog = new ContentDialog
            {
                Title = string.IsNullOrWhiteSpace(title) ? appName : title,
                Content = reason,
                CloseButtonText = UiStrings.Close,
                XamlRoot = Content.XamlRoot,
                Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"]
            };
            await App.GetService<DialogCoordinator>().ShowAsync(async () => await dialog.ShowAsync());
        }
        catch (Exception error)
        {
            _log.Warning(error, "Could not show the launch failure dialog");
        }
    }

    private void OnDownloadSummaryChanged(DownloadSummary summary)
    {
        _lastDownloadSummary = summary;
        ToolTipService.SetToolTip(DownloadsNavItem, summary.ToolTip);
        DownloadIcon.Glyph = summary.HasActiveDownload
            ? GetActionGlyph(summary.Action, summary.Status)
            : "\uE896";
        UpdateDownloadRing();
    }

    private void InitializeDownloadRing()
    {
        if (_downloadRingVisual is not null) return;

        // The navigation icon slot only accepts IconElement, not a Grid with a ProgressRing.
        var compositor = ElementCompositionPreview.GetElementVisual(DownloadIcon).Compositor;
        _downloadRingGeometry = compositor.CreateEllipseGeometry();
        _downloadRingGeometry.Center = new Vector2(16);
        _downloadRingGeometry.Radius = new Vector2(14);
        _downloadRingBrush = compositor.CreateColorBrush();
        var ring = compositor.CreateSpriteShape(_downloadRingGeometry);
        ring.StrokeBrush = _downloadRingBrush;
        ring.StrokeThickness = 2;
        _downloadRingVisual = compositor.CreateShapeVisual();
        _downloadRingVisual.Size = new Vector2(32);
        _downloadRingVisual.CenterPoint = new Vector3(16, 16, 0);
        _downloadRingVisual.RotationAngleInDegrees = -90;
        var trackGeometry = compositor.CreateEllipseGeometry();
        trackGeometry.Center = _downloadRingGeometry.Center;
        trackGeometry.Radius = _downloadRingGeometry.Radius;
        var track = compositor.CreateSpriteShape(trackGeometry);
        track.StrokeThickness = 2;
        track.StrokeBrush = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(64, 128, 128, 128));
        _downloadRingVisual.Shapes.Add(track);
        _downloadRingVisual.Shapes.Add(ring);
        ElementCompositionPreview.SetElementChildVisual(DownloadIcon, _downloadRingVisual);
        UpdateDownloadRing();
    }

    private void UpdateDownloadRing()
    {
        if (_downloadRingVisual is null || _downloadRingGeometry is null || _downloadRingBrush is null) return;

        var summary = _lastDownloadSummary ?? new DownloadSummary();
        _downloadRingVisual.IsVisible = summary.HasActiveDownload;
        _downloadRingBrush.Color = ((SolidColorBrush)DownloadIcon.Foreground).Color;
        _downloadRingGeometry.TrimEnd = summary.IsIndeterminate
            ? 0.25f
            : Math.Clamp(summary.ProgressPercentage / 100f, 0, 1);

        var spin = summary.HasActiveDownload && summary.IsIndeterminate && summary.Status != ActionStatus.Paused;
        if (spin == _downloadRingSpinning) return;
        _downloadRingSpinning = spin;
        if (spin)
        {
            var rotation = _downloadRingVisual.Compositor.CreateScalarKeyFrameAnimation();
            rotation.InsertKeyFrame(0, -90);
            rotation.InsertKeyFrame(1, 270, _downloadRingVisual.Compositor.CreateLinearEasingFunction());
            rotation.Duration = TimeSpan.FromSeconds(1.5);
            rotation.IterationBehavior = AnimationIterationBehavior.Forever;
            _downloadRingVisual.StartAnimation(nameof(Visual.RotationAngleInDegrees), rotation);
        }
        else
        {
            _downloadRingVisual.StopAnimation(nameof(Visual.RotationAngleInDegrees));
            _downloadRingVisual.RotationAngleInDegrees = -90;
        }
    }

    private void NavControl_Navigate(
        Type navPageType,
        NavigationTransitionInfo transitionInfo)
    {
        var currentPageType = ContentFrame.CurrentSourcePageType;
        if (navPageType is null || Equals(currentPageType, navPageType) ||
            Equals(_pendingNavigationPageType, navPageType))
            return;

        _pendingNavigationPageType = navPageType;
        if (!ContentFrame.Navigate(navPageType, null, transitionInfo) &&
            Equals(_pendingNavigationPageType, navPageType))
            _pendingNavigationPageType = null;
    }

    private void ContentFrame_NavigationFailed(object sender, NavigationFailedEventArgs e)
    {
        if (Equals(_pendingNavigationPageType, e.SourcePageType))
            _pendingNavigationPageType = null;
    }
    private void ShowLibrary()
    {
        if (NavControl.MenuItems.Count == 0) return;
        NavControl.SelectedItem = NavControl.MenuItems[0];
        NavControl_Navigate(typeof(LibraryPage), new EntranceNavigationTransitionInfo());
    }

    private void AccountStatusChanged(string providerId, AuthenticationStatus status)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            RefreshTrayMenu();
            // A status change before the frame was ready would otherwise leave an empty window.
            if (ContentFrame.Content is null) ShowLibrary();
            if (status == AuthenticationStatus.LoggedIn && _signInProviderId == providerId &&
                _signInDialog is { } dialog)
            {
                // The dialog stays up until the library is in, so games do not appear one batch at a time.
                dialog.ShowLibraryLoading();
                await _libraryManager.LoadSignedInLibrary(providerId);
                dialog.Hide();
            }
            if (status == AuthenticationStatus.LoggedOut) CloseSignedOutPrompts(providerId);
            if (status is AuthenticationStatus.LoggedIn or AuthenticationStatus.LoggedOut or AuthenticationStatus.LoginFailed)
            {
                try
                {
                    await _libraryManager.GetLibraryData();
                    if (status == AuthenticationStatus.LoggedIn) await _installManager.LoadPendingInstalls();
                }
                catch (Exception ex) { _log.Error(ex, "Could not refresh connected libraries"); }
                RebuildInstalledMenu(force: true);
            }
            ApplyBackdrop();
        });
    }

    private void CloseSignedOutPrompts(string providerId)
    {
        _notifications.Dismiss();
        _epicImportDialog?.ClosePicker();
        if (_gameImportDialog?.ProviderId == providerId) _gameImportDialog.ClosePicker();
    }

    private void SignInRequested(string providerId) => DispatcherQueue.TryEnqueue(async () =>
    {
        if (_signInDialog is not null) return;
        _signInProviderId = providerId;
        var frontend = App.GetService<LauncherFrontendRegistry>().Get(providerId);
        var store = StoreAccountItem.For(_authManager.Accounts.Single(account => account.ProviderId == providerId), frontend);
        var dialog = new Crimson.Controls.SignInDialog(store, frontend.CreateSignInView()) { XamlRoot = Content.XamlRoot };
        _signInDialog = dialog;
        try { await dialog.ShowAsync(); }
        catch (Exception ex) { _log.Error(ex, "Could not open account sign-in for {ProviderId}", providerId); }
        finally
        {
            dialog.EndSignIn();
            _signInDialog = null;
            _signInProviderId = null;
        }
    });
    private void AcrylicPreferenceChanged(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(ApplyBackdrop);

    private void ApplyBackdrop()
    {
        if (_windowClosed) return;
        var acrylic = _settingsManager.AcrylicEnabled && DesktopAcrylicController.IsSupported();
        SystemBackdrop = acrylic ? new DesktopAcrylicBackdrop() : null;
        SolidBackdrop.Opacity = acrylic ? _settingsManager.AcrylicOpacity / 100 : 1;
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        if (App.HandleClosedEvents) return;
        _windowClosed = true;
        // A downloaded update installs now, while Crimson is closed, so the next launch is already the new version. An EA
        // session host outlives Crimson and runs from the same files, so then the update waits for a later start or exit.
        if (!Providers.Ea.EaRuntime.IsHostRunning()) _updates.InstallOnExit();
        _settingsManager.AcrylicChanged -= AcrylicPreferenceChanged;
        SystemBackdrop = null;
        _epicImportDialog?.ClosePicker();
        _gameImportDialog?.ClosePicker();
        _windowSizeConstraints.Dispose();

        _operationErrors.Dispose();
        _cloudSaveConflicts.Dispose();
        _libraryManager.LibraryUpdated -= LibraryUpdatedHandler;
        _libraryManager.GamesAdded -= GamesAddedHandler;
        _notifications.Dismiss();
        _libraryManager.GameStatusUpdated -= GameStatusUpdatedHandler;
        _libraryManager.GameFailed -= ShowLaunchFailure;
        CancelStoreSearch();
        CurrentDownload.SummaryChanged -= OnDownloadSummaryChanged;
        CurrentDownload.Dispose();
        _installManager.OperationUpdated -= OperationUpdatedHandler;
        _authManager.StatusChanged -= AccountStatusChanged;
        _authManager.SignInRequested -= SignInRequested;
        _updates.UpdateFound -= UpdateFoundHandler;
        _updates.DownloadStarted -= UpdateDownloadStartedHandler;
        _updates.DownloadCompleted -= UpdateDownloadCompletedHandler;
        _updates.DownloadFailed -= UpdateDownloadFailedHandler;
        _signInDialog?.Hide();
        _signInDialog?.EndSignIn();

    }

}

/// <summary>A row in the global search suggestions. Named by the item template's <c>x:DataType</c>.</summary>
internal sealed class SearchSuggestion
{
    public required string DisplayText { get; init; }
    public required string Subtitle { get; init; }
    public string? AppName { get; init; }
    public string? StoreQuery { get; init; }
    public StoreDestination? StoreTarget { get; init; }
    public ImageSource? Thumbnail { get; init; }
    public string? IconGlyph { get; init; }
    public bool IsLoading { get; init; }
    public Visibility SkeletonVisibility { get; init; } = Visibility.Collapsed;

    /// <summary>The search box shows this for the suggestion selected with the arrow keys.</summary>
    public override string ToString() => DisplayText;
}
