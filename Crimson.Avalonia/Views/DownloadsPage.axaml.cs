using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Crimson.Avalonia.Services;
using Crimson.ViewModels;
using Serilog;

namespace Crimson.Avalonia.Views;

public partial class DownloadsPage : UserControl, IDisposable
{
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();

    public DownloadsViewModel ViewModel { get; }

    public DownloadsPage()
    {
        InitializeComponent();
        ViewModel = CrimsonServices.Get<DownloadsViewModel>();
        DataContext = ViewModel;

        Loaded += (_, _) => UpdateActiveLayout();
        SizeChanged += (_, _) => UpdateActiveLayout();
    }

    public void Dispose() => ViewModel.Dispose();

    private void UpdateActiveLayout()
    {
        var wide = Bounds.Width >= 840;
        if (wide)
        {
            ActiveDownloadSection.ColumnDefinitions[1].Width = new GridLength(360);
            Grid.SetColumn(TransferDetails, 1);
            Grid.SetRow(TransferDetails, 0);
            Grid.SetColumnSpan(TransferDetails, 1);
            TransferDetails.Margin = new Thickness(20, 0, 0, 0);
            Grid.SetColumnSpan(ActivityChart, 1);
        }
        else
        {
            ActiveDownloadSection.ColumnDefinitions[1].Width = new GridLength(0);
            Grid.SetColumn(TransferDetails, 0);
            Grid.SetRow(TransferDetails, 1);
            Grid.SetColumnSpan(TransferDetails, 2);
            TransferDetails.Margin = new Thickness(0, 12, 0, 0);
            Grid.SetColumnSpan(ActivityChart, 2);
        }
    }

    private void RetryOperation_Click(object? sender, RoutedEventArgs args)
    {
        if (sender is Control { DataContext: DownloadManagerItem item })
            ViewModel.RetryFailedOperation(item);
    }

    private async void ReportProblem_Click(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: DownloadManagerItem { Operation: { } operation } } button)
            await OperationDiagnosticButtons.ReportAsync(button, operation, _log);
    }

    private async void CopyDiagnostics_Click(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: DownloadManagerItem { Operation: { } operation } } button)
            await OperationDiagnosticButtons.CopyAsync(button, operation, _log);
    }
}
