using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Crimson.Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Interfaces;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.ViewModels;

namespace Crimson.Avalonia.Views;

public partial class GameInfoPage : UserControl, INavigationAware
{
    public GameInfoViewModel ViewModel { get; }

    public GameInfoPage()
    {
        InitializeComponent();
        ViewModel = CrimsonServices.Get<GameInfoViewModel>();
        DataContext = ViewModel;

        ViewModel.ShowInstallDialogRequested += ShowInstallDialogAsync;
        ViewModel.FolderPickerRequested += ShowFolderPickerAsync;
        ViewModel.LaunchFailed += ShowLaunchFailure;
    }

    public Task OnNavigatedTo(object parameter) => ViewModel.OnNavigatedTo(parameter);

    public void OnNavigatedFrom()
    {
        ViewModel.ShowInstallDialogRequested -= ShowInstallDialogAsync;
        ViewModel.FolderPickerRequested -= ShowFolderPickerAsync;
        ViewModel.LaunchFailed -= ShowLaunchFailure;
        ViewModel.OnNavigatedFrom();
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
        if (ViewModel.StorePageUri is not { } uri || ViewModel.Game is not { } game) return;
        if (TopLevel.GetTopLevel(this) is not MainWindow window) return;

        window.NavigateToStore(new StoreDestination(game.Id.ProviderId, uri));
    }

    private async void PropertiesButton_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var dialog = new GameManageDialog(ViewModel);
        await dialog.ShowAsync(owner);
    }
}
