using System;
using System.Diagnostics;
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
using Serilog;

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

    private void LanguageBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is SelectingItemsControl { SelectedItem: LanguageOption language })
            ViewModel.ChangeLanguageCommand.Execute(language);
    }

    private void StorageButton_Click(object? sender, RoutedEventArgs e) =>
        (TopLevel.GetTopLevel(this) as MainWindow)?.NavigateToStorageSettings();

    private void RestartButton_Click(object? sender, RoutedEventArgs e)
    {
        var installs = CrimsonServices.Get<LauncherInstaller>();
        if (installs.GetQueueOperations().Count > 0 || installs.CurrentOperation is { IsActive: true })
            return;

        CrimsonServices.Get<Serilog.ILogger>().Information("Restarting Crimson after a language change");
        Process.Start(new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            UseShellExecute = true
        });
        CrimsonServices.Get<Serilog.ILogger>().Information("Restart requested; shutting down");
        (global::Avalonia.Application.Current?.ApplicationLifetime as
            global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
