using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Crimson.Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Interfaces;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.ViewModels;

namespace Crimson.Avalonia.Views;

public partial class GameInfoPage : UserControl, INavigationAware
{
    // From this width the overview gets the room the design was drawn for.
    private const double WideWidth = 1400;

    private Control? _dialog;
    private (Rect Main, Rect Side) _backdropAreas;

    public GameInfoViewModel ViewModel { get; }

    public GameInfoPage()
    {
        InitializeComponent();
        ViewModel = CrimsonServices.Get<GameInfoViewModel>();
        DataContext = ViewModel;

        ViewModel.ShowInstallDialogRequested += ShowInstallDialogAsync;
        ViewModel.FolderPickerRequested += ShowFolderPickerAsync;
        ViewModel.LaunchFailed += ShowLaunchFailure;
        SizeChanged += (_, e) => UpdateLayout(e.NewSize.Width >= WideWidth);
    }

    private void UpdateLayout(bool wide)
    {
        OverviewGrid.ColumnSpacing = wide ? 28 : 20;
        OverviewGrid.ColumnDefinitions[2].Width = new GridLength(wide ? 280 : 260);
        GameTitle.FontSize = wide ? 40 : 32;
    }

    private void PanelBackdrop_LayoutUpdated(object? sender, EventArgs e)
    {
        var offset = OverviewGrid.Bounds.Position;
        var areas = (Main: MainCard.Bounds.Translate(offset), Side: SidePanel.Bounds.Translate(offset));
        if (areas == _backdropAreas) return;

        _backdropAreas = areas;
        PanelBackdrop.Clip = new GeometryGroup
        {
            Children =
            {
                new RectangleGeometry(areas.Main, MainCard.CornerRadius.TopLeft, MainCard.CornerRadius.TopLeft),
                new RectangleGeometry(areas.Side, SidePanel.CornerRadius.TopLeft, SidePanel.CornerRadius.TopLeft)
            }
        };
    }

    public Task OnNavigatedTo(object parameter) => ViewModel.OnNavigatedTo(parameter);

    public void OnNavigatedFrom()
    {
        ViewModel.ShowInstallDialogRequested -= ShowInstallDialogAsync;
        ViewModel.FolderPickerRequested -= ShowFolderPickerAsync;
        ViewModel.LaunchFailed -= ShowLaunchFailure;
        ViewModel.OnNavigatedFrom();
        if (TopLevel.GetTopLevel(this) is not MainWindow window) return;
        window.CloseScreenshot();
        if (_dialog is not null) window.CloseModal(_dialog);
    }

    private void ShowLaunchFailure(string reason)
    {
        if (ViewModel.Game is { } game && TopLevel.GetTopLevel(this) is MainWindow window)
            window.ShowLaunchFailure(game.AppName, reason);
    }

    private async Task ShowInstallDialogAsync()
    {
        var game = ViewModel.Game;
        if (game is null) return;
        if (TopLevel.GetTopLevel(this) is not MainWindow owner) return;

        var dialog = new AppInstallDialog();
        try
        {
            await dialog.ShowAsync(game, owner);
        }
        finally
        {
            dialog.Cleanup();
        }
    }

    private async Task<string> ShowFolderPickerAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return string.Empty;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            Title = UiStrings.InstallLocation
        });

        return folders.FirstOrDefault()?.TryGetLocalPath() ?? string.Empty;
    }

    private void StoreButton_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window) OpenStorePage(window);
    }

    private void OpenStorePage(MainWindow window)
    {
        if (ViewModel is { StorePageUri: { } uri, Game: { } game })
            window.NavigateToStore(new StoreDestination(game.Id.ProviderId, uri));
    }

    private void PreviousScreenshotsButton_Click(object? sender, RoutedEventArgs e) => ScrollScreenshots(-1);

    private void NextScreenshotsButton_Click(object? sender, RoutedEventArgs e) => ScrollScreenshots(1);

    private void ScrollScreenshots(int direction)
    {
        var distance = Math.Max(320, ScreenshotScroller.Viewport.Width * 0.8);
        SmoothScroll.ScrollBy(ScreenshotScroller, new Vector(direction * distance, 0));
    }

    private void ScreenshotButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: StoreProductImage screenshot } &&
            TopLevel.GetTopLevel(this) is MainWindow window)
            window.ShowScreenshot(screenshot);
    }

    private async void PropertiesButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_dialog is not null || TopLevel.GetTopLevel(this) is not MainWindow window) return;

        var dialog = new GameManageDialog(ViewModel);
        _dialog = dialog;
        try
        {
            if (await dialog.ShowAsync(window)) OpenStorePage(window);
        }
        finally
        {
            _dialog = null;
        }
    }
}
