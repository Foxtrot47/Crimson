using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.ViewModels;
using TKCode.Arc;

namespace Crimson.Avalonia.Controls;

/// <summary>Imports a game a store reports as already installed, from the folder the store reports.</summary>
public partial class GameImportDialog : UserControl
{
    private readonly MainWindow _owner;
    private readonly CancellationTokenSource _cancellation = new();

    public GameImportViewModel ViewModel { get; } = CrimsonServices.Get<GameImportViewModel>();

    public GameImportDialog(MainWindow owner)
    {
        InitializeComponent();
        _owner = owner;
        DataContext = ViewModel;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public async Task ShowAsync(string providerId)
    {
        var title = UiStrings.Format(UiStrings.ImportFromProviderFormat,
            CrimsonServices.Get<LauncherRegistry>().Get(providerId).DisplayName);
        var loading = Task.CompletedTask;
        try
        {
            await CrimsonServices.Get<DialogCoordinator>().ShowAsync(() =>
            {
                loading = ViewModel.LoadAsync(providerId, _cancellation.Token);
                return _owner.ShowModalAsync(title, this);
            });
        }
        finally
        {
            _cancellation.Cancel();
            await loading;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.Close();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(GameImportViewModel.Items)) return;
        Games.ItemsSource = ViewModel.Items
            .Select(choice => new RadioCardOption
            {
                Value = choice,
                Label = CreateRow(choice)
            })
            .ToArray();
        Games.SelectedIndex = ViewModel.Items.Count > 0 ? 0 : -1;
    }

    private static Control CreateRow(GameImportChoice choice)
    {
        var image = new RemoteImage
        {
            Width = 36,
            Height = 48,
            DecodeWidth = 96,
            PlaceholderSize = 18,
            CornerRadius = new CornerRadius(4),
            Source = choice.ImageUrl
        };
        var text = new StackPanel
        {
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = choice.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = choice.DetectedPath, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap }
            }
        };
        DockPanel.SetDock(image, Dock.Left);
        return new DockPanel { Children = { image, text } };
    }

    private void Games_SelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        ViewModel.SelectedItem = (Games.SelectedItem as RadioCardOption)?.Value as GameImportChoice;

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => _owner.CloseModal();

    private async void ImportButton_Click(object? sender, RoutedEventArgs e)
    {
        // The view model reports its own failures and keeps the dialog open for another try.
        if (await ViewModel.ImportSelectedAsync(_cancellation.Token)) _owner.CloseModal();
    }
}
