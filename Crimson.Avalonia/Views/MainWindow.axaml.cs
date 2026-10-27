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
using Crimson.Core;
using Crimson.Interfaces;
using Crimson.Models;
using Crimson.Resources;
using Crimson.ViewModels;
using Serilog;
using ArcTabItem = TKCode.Arc.TabItem;

namespace Crimson.Avalonia.Views;

public partial class MainWindow : AtomUI.Desktop.Controls.Window
{
    private readonly AuthManager _authManager;
    private readonly LibraryManager _libraryManager;
    private readonly InstallManager _installManager;
    private readonly ILogger _log;
    private readonly TrayIconService _tray;
    private readonly OperationErrorPresenter _operationErrors;
    private readonly NavigationService _navigation;
    private readonly DownloadsViewModel _downloads;
    private List<Game> _libraryCache = [];
    private bool _updatingNav;
    private int _dialogDepth;
    private bool _exiting;
    private readonly SemaphoreSlim _modalGate = new(1, 1);
    private TaskCompletionSource<object?>? _modalCompletion;

    public MainWindow()
    {
        InitializeComponent();

        _authManager = CrimsonServices.Get<AuthManager>();
        _libraryManager = CrimsonServices.Get<LibraryManager>();
        _installManager = CrimsonServices.Get<InstallManager>();
        _log = CrimsonServices.Get<ILogger>();
        _downloads = CrimsonServices.Get<DownloadsViewModel>();
        DownloadBar.DataContext = _downloads;

        _navigation = new NavigationService(ContentHost, _log);
        _navigation.Navigated += OnNavigated;
        _navigation.CanGoBackChanged += OnCanGoBackChanged;

        _authManager.AuthStatusChanged += OnAuthStatusChanged;
        _libraryManager.LibraryUpdated += OnLibraryUpdated;
        _tray = new TrayIconService(ShowFromTray, ExitApplication, LaunchGameFromTray);
        _operationErrors = new OperationErrorPresenter(
            this,
            _installManager,
            CrimsonServices.Get<DialogCoordinator>(),
            _log);

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;

        UpdateAuthUi(AuthenticationStatus.Checking);
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        CrimsonServices.Get<ThemeService>().Refresh();
        _ = InitializeAuthenticationAsync();


    }

    private async Task InitializeAuthenticationAsync()
    {
        try
        {
            await _authManager.CheckAuthStatus();
        }
        catch (Exception exception)
        {
            _log.Error(exception, "MainWindow: authentication check failed");
        }

        UpdateAuthUi(_authManager.AuthenticationStatus);
    }

    private void OnAuthStatusChanged(object sender, AuthStatusChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() => UpdateAuthUi(e.NewStatus));

    private void UpdateAuthUi(AuthenticationStatus status)
    {
        _log.Information("MainWindow: applying auth status {Status}", status);

        switch (status)
        {
            case AuthenticationStatus.Checking:
                ShowLoginOverlay(UiStrings.CheckingAuthenticationStatus, UiStrings.PleaseWait, showWebView: false);
                break;

            case AuthenticationStatus.LoggedOut:
                LoginOverlay.IsVisible = true;
                LoginStatusPanel.IsVisible = false;
                LoginView.IsVisible = true;
                _ = LoginView.StartSignInAsync();
                break;

            case AuthenticationStatus.LoggedIn:
                LoginOverlay.IsVisible = false;
                LoginView.IsVisible = false;
                _navigation.ResetTo(typeof(LibraryPage));
                _installManager.LoadPendingInstalls();
                break;

            case AuthenticationStatus.LoginFailed:
                ShowLoginOverlay(UiStrings.LoginFailed, UiStrings.PleaseTryAgain, showWebView: true);
                break;
        }
    }

    private void ShowLoginOverlay(string title, string detail, bool showWebView)
    {
        LoginOverlay.IsVisible = true;
        LoginStatusPanel.IsVisible = true;
        LoginView.IsVisible = showWebView;
        LoginStatusText.Text = title;
        LoginDetailText.Text = detail;

        if (showWebView)
            _ = LoginView.StartSignInAsync();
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
        PrimaryNav.SelectedIndex = IndexForPage(_navigation.CurrentPageType);
        _updatingNav = false;
    }

    private static int IndexForPage(Type? pageType) => pageType switch
    {
        var type when type == typeof(StorePage) => 1,
        var type when type == typeof(DownloadsPage) => 2,
        var type when type == typeof(SettingsPage) => 3,
        _ => 0
    };

    private static Type? PageForTag(string tag) => tag switch
    {
        "library" => typeof(LibraryPage),
        "store" => typeof(StorePage),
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

    private void NavTab_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is ArcTabItem { Tag: string tag })
            NavigateToTag(tag);
    }

    private void NavigateToTag(string tag)
    {
        if (_navigation is null)
            return;

        if (PageForTag(tag) is { } page)
            _navigation.NavigateTo(page);
    }

    private void BackButton_Click(object? sender, RoutedEventArgs e) => GoBack();

    private void GoBack()
    {
        if (_navigation.CurrentPage is StorePage storePage && storePage.TryGoBack())
            return;

        _navigation.GoBack();
    }

    internal void NavigateToLibrary() => _navigation.NavigateTo(typeof(LibraryPage));

    internal void NavigateToStore(Uri uri)
    {
        if (_navigation.CurrentPage is StorePage storePage)
        {
            storePage.Open(uri);
            return;
        }

        _navigation.NavigateTo(typeof(StorePage), uri);
    }

    internal void NavigateToGame(string appName) =>
        _navigation.NavigateTo(typeof(GameInfoPage), appName);

    private void OnLibraryUpdated(IEnumerable<Game> games)
    {
        var snapshot = games?.Where(game => !game.IsDlc()).ToList() ?? [];
        Dispatcher.UIThread.Post(() =>
        {
            _libraryCache = snapshot;
            _tray.UpdateGames(
                _libraryCache,
                _authManager.AuthenticationStatus == AuthenticationStatus.LoggedIn,
                appName => _installManager.GetActiveOperationForGame(appName) is not null);
        });
    }

    private void DownloadBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual &&
            visual.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;

        _navigation.NavigateTo(typeof(DownloadsPage));
    }

    private void LaunchGameFromTray(string appName)
    {
        if (_authManager.AuthenticationStatus != AuthenticationStatus.LoggedIn)
            return;

        _ = Task.Run(() => _libraryManager.LaunchApp(appName));
    }

    private void ExitApplication()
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
        _authManager.AuthStatusChanged -= OnAuthStatusChanged;
        _libraryManager.LibraryUpdated -= OnLibraryUpdated;
        _tray.Dispose();
        _operationErrors.Dispose();
        _installManager.Dispose();
    }

    /// <summary>Shows a dialog in the window's in-tree Arc dialog host.</summary>
    internal async Task<object?> ShowModalAsync(string title, Control content, object? actions = null,
        string? description = null)
    {
        await _modalGate.WaitAsync().ConfigureAwait(true);
        try
        {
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
            _modalGate.Release();
        }
    }

    internal void CloseModal(object? result = null)
    {
        if (ModalHost.IsOpen)
            ModalHost.Close(result);
        else
            _modalCompletion?.TrySetResult(result);
    }

    // Retained while the Fluent dialogs are replaced by the Arc dialog host.
    internal void PushDialogBackdrop()
    {
        _dialogDepth++;
        DialogBackdrop.IsVisible = true;
    }

    internal void PopDialogBackdrop()
    {
        _dialogDepth = Math.Max(0, _dialogDepth - 1);
        if (_dialogDepth == 0)
            DialogBackdrop.IsVisible = false;
    }
}
