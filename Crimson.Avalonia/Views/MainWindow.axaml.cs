using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crimson.Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Stores;
using Crimson.Core;
using Crimson.Interfaces;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Resources;
using Crimson.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using ArcTabItem = TKCode.Arc.TabItem;

namespace Crimson.Avalonia.Views;

public partial class MainWindow : AtomUI.Desktop.Controls.Window
{
    private const string StoreTagPrefix = "store:";

    private readonly LauncherAuthentication _accounts;
    private readonly LauncherStores _stores;
    private readonly LauncherLibrary _libraryManager;
    private readonly LauncherInstaller _installManager;
    private readonly ILogger _log;
    private readonly TrayIconService _tray;
    private readonly OperationErrorPresenter _operationErrors;
    private readonly CloudSaveConflictPresenter _cloudSaveConflicts;
    private readonly NavigationService _navigation;
    private readonly DownloadsViewModel _downloads;
    private bool _updatingNav;
    private bool _exiting;
    private readonly SemaphoreSlim _modalGate = new(1, 1);
    private TaskCompletionSource<object?>? _modalCompletion;
    private (string ProviderId, Control View)? _signIn;
    private (string ProviderId, Control View)? _import;

    public MainWindow()
    {
        InitializeComponent();

        _accounts = CrimsonServices.Get<LauncherAuthentication>();
        _stores = CrimsonServices.Get<LauncherStores>();
        _libraryManager = CrimsonServices.Get<LauncherLibrary>();
        _installManager = CrimsonServices.Get<LauncherInstaller>();
        _log = CrimsonServices.Get<ILogger>();
        _downloads = CrimsonServices.Get<DownloadsViewModel>();
        DownloadBar.DataContext = _downloads;
        AddStoreTabs();
        // The bar keeps Arc's own rounding (see ThemeService); its frame shares a token with every other control.
        PrimaryNav.TemplateApplied += (_, e) =>
            e.NameScope.Get<Border>("PART_ListShell").CornerRadius = new CornerRadius(18);
        // Before the press selects a tab, so only a tab that was already selected counts.
        PrimaryNav.AddHandler(PointerPressedEvent, PrimaryNav_PointerPressed, RoutingStrategies.Tunnel);

        _navigation = new NavigationService(ContentHost, _log);
        _navigation.Navigated += OnNavigated;
        _navigation.CanGoBackChanged += OnCanGoBackChanged;

        _accounts.StatusChanged += OnAccountStatusChanged;
        _accounts.SignInRequested += OnSignInRequested;
        _libraryManager.LibraryUpdated += OnLibraryUpdated;
        _libraryManager.GamesAdded += OnGamesAdded;
        _libraryManager.GameFailed += ShowLaunchFailure;
        _libraryManager.GameStatusUpdated += OnGameStatusUpdated;
        _installManager.OperationUpdated += OnOperationUpdated;
        _tray = new TrayIconService(this);
        _operationErrors = new OperationErrorPresenter(
            this,
            _installManager,
            _libraryManager,
            CrimsonServices.Get<DialogCoordinator>(),
            _log);
        _cloudSaveConflicts = new CloudSaveConflictPresenter(
            this,
            CrimsonServices.Host.Services.GetServices<ICloudSaveConflictSource>(),
            _libraryManager,
            CrimsonServices.Get<DialogCoordinator>(),
            _log);
        _ = new ElevationNoticePresenter(
            this,
            CrimsonServices.Get<ElevationNotice>(),
            CrimsonServices.Get<DialogCoordinator>(),
            _log);

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;

        // The shell opens on the library; it must not wait for an account check.
        _navigation.ResetTo(typeof(LibraryPage));
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    internal void ToggleFromTray()
    {
        if (IsVisible) Hide();
        else ShowFromTray();
    }

    internal void OpenLibraryFromTray() => OpenFromTray("library");

    internal void OpenStoreFromTray() => OpenFromTray(StoreTagPrefix + _stores.Providers[0].Id);

    private void OpenFromTray(string tag)
    {
        ShowFromTray();
        if (_accounts.Accounts.Any(account => account.IsConnected)) NavigateToTag(tag);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        CrimsonServices.Get<ThemeService>().Refresh();
        // Each store's outcome arrives through OnAccountStatusChanged.
        _ = Task.Run(_accounts.CheckAllAuthStatuses);
    }

    private void OnAccountStatusChanged(string providerId, AuthenticationStatus status) =>
        Dispatcher.UIThread.Post(async () =>
        {
            _log.Information("MainWindow: {ProviderId} account is {Status}", providerId, status);
            UpdateTray();
            if (status == AuthenticationStatus.LoggedIn && _signIn?.ProviderId == providerId)
                CloseModal(_signIn.Value.View);
            if (status == AuthenticationStatus.LoggedOut)
            {
                CrimsonServices.Get<NotificationService>().Dismiss();
                if (_import?.ProviderId == providerId) CloseModal(_import.Value.View);
            }
            if (status is not (AuthenticationStatus.LoggedIn or AuthenticationStatus.LoggedOut
                or AuthenticationStatus.LoginFailed))
                return;

            try
            {
                await _libraryManager.GetLibraryData();
                // A restored install is matched against the library, so that has to be loaded first.
                if (status == AuthenticationStatus.LoggedIn) await _installManager.LoadPendingInstalls();
            }
            catch (Exception exception)
            {
                _log.Error(exception, "MainWindow: could not refresh the connected libraries");
            }
        });

    private void OnSignInRequested(string providerId) => Dispatcher.UIThread.Post(async () =>
    {
        if (_signIn is not null) return;
        var view = StoreFrontend.Get(providerId).CreateSignInView();
        if (((IStoreSignInView)view).PreferredHeight is { } height)
            view.Height = Math.Min(height, Bounds.Height - 220);
        _signIn = (providerId, view);
        try
        {
            var store = _accounts.Accounts.Single(account => account.ProviderId == providerId).DisplayName;
            await ShowModalAsync(UiStrings.Format(UiStrings.SignInToStoreFormat, store), view);
        }
        catch (Exception exception)
        {
            _log.Error(exception, "MainWindow: could not open sign-in for {ProviderId}", providerId);
        }
        finally
        {
            ((IStoreSignInView)view).Stop();
            _signIn = null;
        }
    });

    internal async Task ShowImportAsync()
    {
        if (await TryShowAsync(() => new ImportSourceDialog(this).RunAsync())) return;
        ReportImportFailure("import_dialog_failed", UiStrings.TheImportWindowCouldNotBeOpened);
    }

    internal async Task ShowEpicImportAsync()
    {
        if (await TryShowAsync(() =>
            {
                var dialog = new EpicImportDialog(this);
                _import = (EpicLauncherProvider.ProviderId, dialog);
                return dialog.ShowAsync();
            })) return;
        ReportImportFailure("epic_import_dialog_failed", UiStrings.TheEpicImportWindowCouldNotBeOpened);
    }

    internal async Task ShowGameImportAsync(string providerId)
    {
        if (await TryShowAsync(() =>
            {
                var dialog = new GameImportDialog(this);
                _import = (providerId, dialog);
                return dialog.ShowAsync(providerId);
            })) return;
        ReportImportFailure("import_dialog_failed", UiStrings.TheImportWindowCouldNotBeOpened);
    }

    private async Task<bool> TryShowAsync(Func<Task> show)
    {
        try
        {
            await show();
            return true;
        }
        catch (Exception exception)
        {
            _log.Error(exception, "MainWindow: an import dialog failed");
            return false;
        }
        finally
        {
            _import = null;
        }
    }

    private void ReportImportFailure(string code, string message)
    {
        if (_navigation.CurrentPage is LibraryPage library)
            library.ViewModel.ActionErrorMessage = UiStrings.Format(UiStrings.MessageSuggestionFormat, message,
                UiStrings.TryAgainOrRestartCrimson);
        _installManager.ReportPreparationFailure(string.Empty, ActionType.Import, new OperationFailure(
            OperationFailureKind.Unknown, code, message, UiStrings.TryAgainOrRestartCrimson, false));
    }

    private void OnCanGoBackChanged(object? sender, EventArgs e) =>
        BackButton.IsVisible = _navigation.CanGoBack;

    private void OnNavigated(object? sender, EventArgs e)
    {
        if (!_navigation.CanGoBack)
            BackButton.IsVisible = false;
        else
            BackButton.IsVisible = true;

        _updatingNav = true;
        var tag = TagForPage(_navigation.CurrentPage);
        PrimaryNav.SelectedItem = PrimaryNav.Items.OfType<ArcTabItem>().First(tab => tag.Equals(tab.Tag));
        _updatingNav = false;
    }

    private void AddStoreTabs()
    {
        var index = 1;
        foreach (var provider in _stores.Providers)
        {
            var store = StoreFrontend.Get(provider.Id);
            PrimaryNav.Items.Insert(index++, new ArcTabItem
            {
                Tag = StoreTagPrefix + provider.Id,
                Header = new StackPanel
                {
                    Orientation = global::Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new StoreLogo { Store = store, Width = 16, Height = 16 },
                        new TextBlock
                        {
                            Text = provider.Store!.DisplayName,
                            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center
                        }
                    }
                }
            });
        }
    }

    private static string TagForPage(Control? page) => page switch
    {
        StorePage store => StoreTagPrefix + store.ProviderId,
        DownloadsPage => "downloads",
        SettingsPage or StorageSettingsPage => "settings",
        _ => "library"
    };

    private static Type? PageForTag(string tag) => tag switch
    {
        "library" => typeof(LibraryPage),
        "downloads" => typeof(DownloadsPage),
        "settings" => typeof(SettingsPage),
        _ => null
    };

    private void PrimaryNav_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingNav || sender is not SelectingItemsControl nav ||
            nav.SelectedItem is not ArcTabItem { Tag: string tag })
            return;

        NavigateToTag(tag);
    }

    /// <summary>Pressing the current tab returns to its first page; selection does not change, so no event says so.</summary>
    private void PrimaryNav_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(PrimaryNav).Properties.IsLeftButtonPressed &&
            (e.Source as Visual)?.FindAncestorOfType<ArcTabItem>(includeSelf: true) is { IsSelected: true, Tag: string tag })
            NavigateToTag(tag);
    }

    private void NavigateToTag(string tag)
    {
        if (_navigation is null)
            return;

        if (tag.StartsWith(StoreTagPrefix, StringComparison.Ordinal))
        {
            var provider = _stores.Providers.First(provider => provider.Id == tag[StoreTagPrefix.Length..]);
            NavigateToStore(new StoreDestination(provider.Id, provider.Store!.HomeUri));
            return;
        }

        if (PageForTag(tag) is { } page)
            _navigation.NavigateTo(page);
    }

    private void BackButton_Click(object? sender, RoutedEventArgs e) => GoBack();

    internal void GoBack()
    {
        if (_navigation.CurrentPage is StorePage storePage && storePage.TryGoBack())
            return;

        _navigation.GoBack();
    }

    internal void NavigateToLibrary() => _navigation.NavigateTo(typeof(LibraryPage));

    internal void NavigateToStore(StoreDestination destination)
    {
        if (_navigation.CurrentPage is StorePage storePage && storePage.ProviderId == destination.ProviderId)
        {
            storePage.Open(destination);
            return;
        }

        _navigation.NavigateTo(typeof(StorePage), destination);
    }

    internal void NavigateToSettings() => _navigation.NavigateTo(typeof(SettingsPage));

    internal void NavigateToStorageSettings() => _navigation.NavigateTo(typeof(StorageSettingsPage));

    internal void NavigateToGame(string appName) =>
        _navigation.NavigateTo(typeof(GameInfoPage), appName);

    private void OnLibraryUpdated(IEnumerable<LauncherGame> games) => Dispatcher.UIThread.Post(UpdateTray);

    private void OnGameStatusUpdated(LauncherGame game) => Dispatcher.UIThread.Post(UpdateTray);

    private void OnOperationUpdated(OperationSnapshot operation) => Dispatcher.UIThread.Post(UpdateTray);

    private void UpdateTray() => _tray.UpdateGames(
        _libraryManager.CachedGames,
        _accounts.Accounts.Any(account => account.IsConnected),
        appName => _installManager.GetActiveOperationForGame(appName) is not null);

    private void OnGamesAdded(IReadOnlyList<LauncherGame> games)
    {
        var accountGeneration = _libraryManager.AccountGeneration;
        if (LibraryNotification.ForAddedGames(games) is not { } notification) return;
        Dispatcher.UIThread.Post(() =>
        {
            // The account may have changed while this was queued.
            if (accountGeneration == _libraryManager.AccountGeneration)
                CrimsonServices.Get<NotificationService>().Show(notification);
        });
    }

    private void DownloadBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual &&
            visual.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;

        _navigation.NavigateTo(typeof(DownloadsPage));
    }

    internal void LaunchGameFromTray(string appName)
    {
        // The menu may be older than the state it shows.
        var providerId = GameId.Parse(appName).ProviderId;
        if (_accounts.Accounts.Single(account => account.ProviderId == providerId).IsConnected &&
            _installManager.GetActiveOperationForGame(appName) is null)
            _ = LaunchAndReportAsync(appName);
    }

    private async Task LaunchAndReportAsync(string appName)
    {
        try
        {
            if (await Task.Run(() => _libraryManager.LaunchApp(appName))) return;
            if (_libraryManager.LastLaunchError is { Length: > 0 } reason)
                ShowLaunchFailure(appName, reason);
        }
        catch (Exception exception)
        {
            _log.Warning("MainWindow: launching {AppName} failed ({ErrorType})", appName, exception.GetType().Name);
        }
    }

    /// <summary>Shows why a game did not start, from any page, the tray or a shortcut.</summary>
    internal void ShowLaunchFailure(string appName, string reason) =>
        Dispatcher.UIThread.Post(() => _ = ShowLaunchFailureAsync(appName, reason));

    private async Task ShowLaunchFailureAsync(string appName, string reason)
    {
        try
        {
            ShowFromTray();
            var title = _libraryManager.GetGameInfo(appName)?.AppTitle;
            var close = new TKCode.Arc.Button
            {
                Content = UiStrings.Close,
                Variant = TKCode.Arc.ButtonVariant.Secondary,
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Right
            };
            close.Click += (_, _) => CloseModal();
            var body = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = reason, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap },
                    close
                }
            };
            await CrimsonServices.Get<DialogCoordinator>().ShowAsync(() =>
                ShowModalAsync(string.IsNullOrWhiteSpace(title) ? appName : title, body));
        }
        catch (Exception exception)
        {
            _log.Warning(exception, "Could not show the launch failure dialog");
        }
    }

    /// <summary>Starts Crimson again once this process has released its single-instance claim.</summary>
    internal void RestartApplication()
    {
        Program.RestartOnExit = true;
        ExitApplication();
    }

    internal void ExitApplication()
    {
        _exiting = true;
        if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_exiting) return;

        e.Cancel = true;
        Hide();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _accounts.StatusChanged -= OnAccountStatusChanged;
        _accounts.SignInRequested -= OnSignInRequested;
        _libraryManager.LibraryUpdated -= OnLibraryUpdated;
        _libraryManager.GamesAdded -= OnGamesAdded;
        _libraryManager.GameFailed -= ShowLaunchFailure;
        _libraryManager.GameStatusUpdated -= OnGameStatusUpdated;
        _installManager.OperationUpdated -= OnOperationUpdated;
        _tray.Dispose();
        _operationErrors.Dispose();
        _cloudSaveConflicts.Dispose();
    }

    /// <summary>Shows a dialog in the window's in-tree Arc dialog host.</summary>
    internal async Task<object?> ShowModalAsync(string title, Control content, object? actions = null,
        string? description = null, Func<bool>? canClose = null)
    {
        await _modalGate.WaitAsync().ConfigureAwait(true);
        // A store page is a native window that would cover the dialog.
        var coversDialogs = _navigation.CurrentPage as StorePage;
        EventHandler<TKCode.Arc.OverlayClosingEventArgs> closing = (_, e) => e.Cancel = canClose?.Invoke() == false;
        ModalHost.Closing += closing;
        try
        {
            if (coversDialogs is not null) coversDialogs.IsVisible = false;
            ModalHost.Title = title;
            ModalHost.Description = description;
            ModalHost.Content = content;
            ModalHost.Actions = actions;

            var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _modalCompletion = completion;
            EventHandler<TKCode.Arc.OverlayClosedEventArgs>? handler = null;
            handler = (_, _) =>
            {
                ModalHost.Closed -= handler;
                if (ReferenceEquals(_modalCompletion, completion))
                    _modalCompletion = null;
                completion.TrySetResult(ModalHost.CloseResult);
            };
            ModalHost.Closed += handler;
            ModalHost.IsOpen = true;
            return await completion.Task.ConfigureAwait(true);
        }
        finally
        {
            ModalHost.Closing -= closing;
            // Releases a page held by the dialog, such as a sign-in browser.
            ModalHost.Content = null;
            if (coversDialogs is not null) coversDialogs.IsVisible = true;
            _modalGate.Release();
        }
    }

    internal void ShowScreenshot(StoreProductImage screenshot) => Screenshot.Open(screenshot);

    internal void CloseScreenshot() => Screenshot.Close();

    /// <summary>Closes the dialog only while it shows <paramref name="content"/>.</summary>
    internal void CloseModal(Control content)
    {
        if (ReferenceEquals(ModalHost.Content, content)) CloseModal(result: null);
    }

    internal void CloseModal(object? result = null)
    {
        if (ModalHost.IsOpen)
            ModalHost.Close(result);
        else
            _modalCompletion?.TrySetResult(result);
    }
}
