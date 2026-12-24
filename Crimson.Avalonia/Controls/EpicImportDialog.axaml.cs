using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Resources;
using Crimson.ViewModels;

namespace Crimson.Avalonia.Controls;

/// <summary>Imports games the Epic Games Launcher has installed.</summary>
public partial class EpicImportDialog : UserControl
{
    private readonly MainWindow _owner;
    private readonly CancellationTokenSource _cancellation = new();

    public EpicImportViewModel ViewModel { get; } = CrimsonServices.Get<EpicImportViewModel>();

    public EpicImportDialog(MainWindow owner)
    {
        InitializeComponent();
        _owner = owner;
        DataContext = ViewModel;
    }

    public async Task ShowAsync()
    {
        var loading = Task.CompletedTask;
        try
        {
            await CrimsonServices.Get<DialogCoordinator>().ShowAsync(() =>
            {
                loading = ViewModel.LoadAsync(_cancellation.Token);
                return _owner.ShowModalAsync(UiStrings.ImportFromEpic, this);
            });
        }
        finally
        {
            _cancellation.Cancel();
            await loading;
            ViewModel.Close();
        }
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => _owner.CloseModal(this);

    private async void ImportButton_Click(object? sender, RoutedEventArgs e)
    {
        // The view model reports its own failures and keeps the dialog open for another try.
        if (await ViewModel.ImportSelectedAsync(_cancellation.Token)) _owner.CloseModal(this);
    }
}
