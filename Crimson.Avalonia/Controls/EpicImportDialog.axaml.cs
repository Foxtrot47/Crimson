using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Resources;
using Crimson.ViewModels;
using Serilog;

namespace Crimson.Avalonia.Controls;

public partial class EpicImportDialog : UserControl
{
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private CancellationTokenSource? _cancellation;
    private MainWindow? _owner;

    public EpicImportViewModel ViewModel { get; }

    public EpicImportDialog()
    {
        InitializeComponent();
        ViewModel = CrimsonServices.Get<EpicImportViewModel>();
        DataContext = ViewModel;
    }

    public async Task ShowAsync(Window owner)
    {
        if (owner is not MainWindow mainWindow)
            return;

        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = new CancellationTokenSource();
        _owner = mainWindow;

        var showTask = mainWindow.ShowModalAsync(UiStrings.Import, this);
        try
        {
            try
            {
                await ViewModel.LoadAsync(_cancellation.Token);
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _log.Error(exception, "EpicImportDialog: failed to load");
            }

            await showTask;
        }
        finally
        {
            _owner = null;
            OnDialogClosed();
        }
    }

    private async void ImportButton_Click(object? sender, RoutedEventArgs e)
    {
        var cancellation = _cancellation;
        if (cancellation is null)
            return;

        try
        {
            if (await ViewModel.ImportSelectedAsync(cancellation.Token))
                _owner?.CloseModal(true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _log.Error(exception, "EpicImportDialog: import failed");
        }
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => _owner?.CloseModal(false);

    private void OnDialogClosed()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
        ViewModel.Close();
    }
}
