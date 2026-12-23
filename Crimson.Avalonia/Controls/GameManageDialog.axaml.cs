using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.ViewModels;
using Serilog;
using ArcDialog = TKCode.Arc.Dialog;

namespace Crimson.Avalonia.Controls;

public partial class GameManageDialog : UserControl
{
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private readonly LauncherInstaller _installs = CrimsonServices.Get<LauncherInstaller>();
    private readonly InstallLanguageSelection _languages = new();
    private MainWindow? _owner;

    public GameInfoViewModel ViewModel { get; }

    public GameManageDialog(GameInfoViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;
    }

    public async Task ShowAsync(Window owner)
    {
        if (owner is not MainWindow mainWindow)
            return;

        if (ViewModel.Game is not { } game)
            return;

        _owner = mainWindow;
        VerifyButton.IsVisible = _installs.Supports(game.AppName, ActionType.Repair);
        MoveButton.IsVisible = _installs.Supports(game.AppName, ActionType.Move);
        UninstallButton.IsVisible = _installs.Supports(game.AppName, ActionType.Uninstall);
        using var cancellation = new CancellationTokenSource();
        var loading = LoadLanguagesAsync(game.AppName, cancellation.Token);
        try
        {
            await mainWindow.ShowModalAsync(UiStrings.OpenGameProperties, this);
        }
        finally
        {
            _owner = null;
            cancellation.Cancel();
            await loading;
        }
    }

    private async Task LoadLanguagesAsync(string appName, CancellationToken token)
    {
        if (!_installs.Supports(appName, ActionType.Repair)) return;
        try
        {
            var choice = await _installs.GetInstallLanguages(appName, token);
            if (choice is null || token.IsCancellationRequested) return;
            _languages.Load(choice);
            LanguageList.ItemsSource = _languages.Items;
            _languages.PropertyChanged += (_, _) => ApplyLanguagesButton.IsEnabled = _languages.CanApply;
            LanguageSection.IsVisible = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _log.Warning("GameManageDialog: install languages could not be loaded: {ErrorType}", exception.GetType().Name);
            LanguageError.Title = UiStrings.Format(UiStrings.MessageSuggestionFormat,
                UiStrings.InstallLanguagesCouldNotBeLoaded, UiStrings.ReopenPropertiesAndTryAgain);
            LanguageError.IsOpen = true;
        }
    }

    private void ApplyLanguagesButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!_languages.CanApply) return;
        ViewModel.ChangeLanguagesCommand.Execute(_languages.SelectedCodes);
        _owner?.CloseModal();
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => _owner?.CloseModal();

    private async void VerifyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(UiStrings.Repair, UiStrings.Verify, UiStrings.Cancel))
            return;

        ViewModel.VerifyRepairCommand.Execute(null);
        _owner?.CloseModal();
    }

    private void MoveButton_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel.MoveGameCommand.Execute(null);
        _owner?.CloseModal();
    }

    private async void UninstallButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(UiStrings.Uninstall, UiStrings.Uninstall, UiStrings.Cancel))
            return;

        ViewModel.UninstallCommand.Execute(null);
        _owner?.CloseModal();
    }

    private async Task<bool> ConfirmAsync(string title, string primaryText, string closeText)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return false;

        try
        {
            return await ArcDialog.ConfirmAsync(owner, title, title, primaryText, closeText,
                title == UiStrings.Uninstall);
        }
        catch (Exception exception)
        {
            _log.Warning(exception, "GameManageDialog: confirmation failed");
            return false;
        }
    }
}
