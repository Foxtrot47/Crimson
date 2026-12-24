using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Stores;
using Crimson.Core;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.ViewModels;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Crimson.Avalonia.Views;

public partial class SettingsPage : UserControl
{
    public SettingsViewModel ViewModel { get; }

    public SettingsPage()
    {
        InitializeComponent();
        ViewModel = CrimsonServices.Get<SettingsViewModel>();
        DataContext = ViewModel;
        StoreAccounts.ItemsSource = StoreAccountItem.Create(ViewModel.Accounts);

        LanguageBox.TextSelector = item => (item as LanguageOption)?.DisplayName ?? string.Empty;

        ThemeModeControl.ItemsSource = new[]
        {
            new SegmentedOption
            {
                Value = "system",
                Label = UiStrings.ThemeSystem,
                Accessory = new LucideIcon { Kind = LucideIconKind.Monitor, Size = 14 }
            },
            new SegmentedOption
            {
                Value = "light",
                Label = UiStrings.ThemeLight,
                Accessory = new LucideIcon { Kind = LucideIconKind.Sun, Size = 14 }
            },
            new SegmentedOption
            {
                Value = "dark",
                Label = UiStrings.ThemeDark,
                Accessory = new LucideIcon { Kind = LucideIconKind.Moon, Size = 14 }
            }
        };

        for (var index = 0; index < ViewModel.ThemeModes.Count; index++)
        {
            if (ViewModel.ThemeModes[index].Code != ViewModel.SelectedThemeMode.Code)
                continue;

            ThemeModeControl.SelectedIndex = index;
            break;
        }
    }

    private void ThemeMode_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var index = ThemeModeControl.SelectedIndex;
        if (index < 0 || index >= ViewModel.ThemeModes.Count)
            return;

        ViewModel.ChangeThemeCommand.Execute(ViewModel.ThemeModes[index]);
    }

    private async void LanguageBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not SelectingItemsControl { SelectedItem: LanguageOption language } ||
            language == ViewModel.SelectedLanguage) return;

        LanguageBox.IsEnabled = false;
        await ViewModel.ChangeLanguageCommand.ExecuteAsync(language);
        LanguageBox.IsEnabled = true;
        if (ViewModel is { IsLanguageRestartRequired: true, HasLanguageError: false })
            await OfferRestartAsync();
    }

    private void StorageButton_Click(object? sender, RoutedEventArgs e) =>
        (TopLevel.GetTopLevel(this) as MainWindow)?.NavigateToStorageSettings();

    private async void RestartButton_Click(object? sender, RoutedEventArgs e) => await OfferRestartAsync();

    private async Task OfferRestartAsync()
    {
        ViewModel.LanguageErrorMessage = string.Empty;
        if (HasPendingOperations())
        {
            ViewModel.LanguageErrorMessage = UiStrings.LanguageRestartBusy;
            return;
        }

        var confirmed = await CrimsonServices.Get<DialogCoordinator>().ShowAsync(() => Dialog.ConfirmAsync(
            this, UiStrings.RestartCrimson, UiStrings.LanguageRestartPrompt, UiStrings.RestartCrimson, UiStrings.Later, false));
        if (!confirmed || TopLevel.GetTopLevel(this) is not MainWindow window) return;

        // Work may have started while the question was open.
        if (HasPendingOperations())
            ViewModel.LanguageErrorMessage = UiStrings.LanguageRestartBusy;
        else
            window.RestartApplication();
    }

    private static bool HasPendingOperations()
    {
        var installs = CrimsonServices.Get<LauncherInstaller>();
        return installs.CurrentOperation is { IsActive: true } || installs.GetQueueOperations().Count > 0;
    }
}
