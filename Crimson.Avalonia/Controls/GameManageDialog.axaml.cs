using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Resources;
using Crimson.ViewModels;
using Serilog;
using ArcDialog = TKCode.Arc.Dialog;

namespace Crimson.Avalonia.Controls;

public partial class GameManageDialog : UserControl
{
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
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

        _owner = mainWindow;
        try
        {
            await mainWindow.ShowModalAsync(UiStrings.OpenGameProperties, this);
        }
        finally
        {
            _owner = null;
        }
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
