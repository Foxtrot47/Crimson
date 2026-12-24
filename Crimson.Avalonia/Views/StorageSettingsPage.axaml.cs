using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Crimson.Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Interfaces;
using Crimson.ViewModels;

namespace Crimson.Avalonia.Views;

/// <summary>Settings sub-page showing cache usage per category.</summary>
public partial class StorageSettingsPage : UserControl, INavigationAware
{
    public SettingsViewModel ViewModel { get; }

    public StorageSettingsPage()
    {
        ViewModel = CrimsonServices.Get<SettingsViewModel>();
        InitializeComponent();
        DataContext = ViewModel;
    }

    public Task OnNavigatedTo(object parameter)
    {
        ViewModel.CacheUsageChanged += OnCacheUsageChanged;
        return ViewModel.LoadCacheUsageCommand.ExecuteAsync(null);
    }

    public void OnNavigatedFrom() => ViewModel.CacheUsageChanged -= OnCacheUsageChanged;

    private void SettingsButton_Click(object? sender, RoutedEventArgs e) =>
        (TopLevel.GetTopLevel(this) as MainWindow)?.GoBack();

    private void OnCacheUsageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(RenderUsageBar);

    private void RenderUsageBar()
    {
        UsageBar.ColumnDefinitions.Clear();
        UsageBar.Children.Clear();
        var rows = Rows.Children.OfType<CacheCategoryRow>()
            .Where(row => row.DataContext is CacheCategory { Bytes: > 0 })
            .ToList();
        for (var index = 0; index < rows.Count; index++)
        {
            var category = (CacheCategory)rows[index].DataContext!;
            UsageBar.ColumnDefinitions.Add(new ColumnDefinition(category.Bytes, GridUnitType.Star));
            // The gap keeps neighbours distinguishable without relying on colour alone.
            var segment = new Border { Margin = new Thickness(0, 0, index < rows.Count - 1 ? 2 : 0, 0) };
            segment.Bind(Border.BackgroundProperty, rows[index].GetObservable(CacheCategoryRow.SwatchProperty));
            ToolTip.SetTip(segment, $"{category.Name}: {category.SizeText}");
            Grid.SetColumn(segment, index);
            UsageBar.Children.Add(segment);
        }
    }
}
