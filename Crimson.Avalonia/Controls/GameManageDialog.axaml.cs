using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Resources;
using Crimson.Utils;
using Crimson.ViewModels;
using Serilog;
using TKCode.Arc;

namespace Crimson.Avalonia.Controls;

/// <summary>Properties of an installed game: its files, shortcut, add-ons and languages.</summary>
public partial class GameManageDialog : UserControl
{
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private readonly LauncherInstaller _installs = CrimsonServices.Get<LauncherInstaller>();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly List<(string Label, Control Panel)> _sections;
    private MainWindow? _owner;
    private bool _storeRequested;

    public GameInfoViewModel ViewModel { get; }
    public GameDlcViewModel Dlcs { get; } = new(
        CrimsonServices.Get<EpicLibraryManager>(),
        CrimsonServices.Get<EpicInstallManager>(),
        CrimsonServices.Get<IUiDispatcher>());
    public InstallLanguageSelection Languages { get; } = new();

    public GameManageDialog(GameInfoViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _sections = [(UiStrings.General, GeneralPanel), (UiStrings.InstalledFiles, FilesPanel)];
    }

    private string AppName => ViewModel.Game?.AppName ?? string.Empty;

    /// <summary>Returns whether the store page was asked for; it opens after the dialog has closed.</summary>
    public async Task<bool> ShowAsync(MainWindow owner)
    {
        if (ViewModel.Game is not { } game) return false;

        _owner = owner;
        // Keeps the dialog inside the smallest window.
        SectionScroller.Height = Math.Min(340, owner.Bounds.Height - 320);
        VerifyButton.IsVisible = _installs.Supports(game.AppName, ActionType.Repair);
        MoveButton.IsVisible = _installs.Supports(game.AppName, ActionType.Move);
        UninstallSection.IsVisible = _installs.Supports(game.AppName, ActionType.Uninstall);

        // Only Epic installs add-ons on their own; other stores bundle them into the game.
        var dlcLoading = Task.CompletedTask;
        if (game.Id.ProviderId == EpicLauncherProvider.ProviderId)
        {
            _sections.Add((UiStrings.DLC, DlcPanel));
            if (CrimsonServices.Get<EpicLibraryManager>().GetGameInfo(game.Id.LocalId) is { } epicGame)
                dlcLoading = Dlcs.LoadAsync(epicGame, _cancellation.Token);
        }
        ShowSections();

        var loading = Task.WhenAll(dlcLoading, LoadInstalledSizeAsync(game.AppName), LoadLanguagesAsync(game.AppName));
        try
        {
            await CrimsonServices.Get<DialogCoordinator>().ShowAsync(
                () => owner.ShowModalAsync(game.AppTitle, this), _cancellation.Token);
            return _storeRequested;
        }
        finally
        {
            _cancellation.Cancel();
            Dlcs.Close();
            await loading;
        }
    }

    private void Close() => _owner?.CloseModal(this);

    private void ShowSections()
    {
        var selected = Math.Max(0, Sections.SelectedIndex);
        Sections.ItemsSource = _sections
            .Select(section => new SegmentedOption { Value = section.Panel, Label = section.Label })
            .ToArray();
        Sections.SelectedIndex = selected;
    }

    private void Sections_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Sections.SelectedItem is not SegmentedOption { Value: Control selected }) return;
        CancelConfirmations();
        foreach (var (_, panel) in _sections)
            panel.IsVisible = panel == selected;
        SectionScroller.Offset = default;
    }

    private async Task LoadInstalledSizeAsync(string appName)
    {
        try
        {
            var size = await _installs.GetInstalledSizeBytes(appName, _cancellation.Token);
            InstalledSize.Text = size.HasValue
                ? StorageSizeFormatter.FormatMebibytes(size.Value / 1048576d)
                : UiStrings.Unavailable;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
    }

    private async Task LoadLanguagesAsync(string appName)
    {
        if (!_installs.Supports(appName, ActionType.Repair)) return;
        try
        {
            var choice = await _installs.GetInstallLanguages(appName, _cancellation.Token);
            if (choice is null || _cancellation.IsCancellationRequested) return;
            Languages.Load(choice);
            _sections.Add((UiStrings.InstallLanguages, LanguagesPanel));
            ShowSections();
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _log.Warning("GameManageDialog: install languages could not be loaded: {ErrorType}", exception.GetType().Name);
            if (_cancellation.IsCancellationRequested) return;
            ReportFailure(ActionType.Repair, OperationFailureKind.Unknown, "install_languages_unavailable",
                UiStrings.InstallLanguagesCouldNotBeLoaded, UiStrings.ReopenPropertiesAndTryAgain);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || !(UninstallConfirmation.IsVisible || DlcConfirmation.IsVisible)) return;
        // Escape answers the open question first; the next one closes the dialog.
        e.Handled = true;
        CancelConfirmations();
    }

    private static void ShowConfirmation(Control confirmation, Control cancel)
    {
        confirmation.IsVisible = true;
        // Neither focusing nor scrolling works before the question has been laid out.
        Dispatcher.UIThread.Post(() =>
        {
            cancel.Focus();
            confirmation.BringIntoView();
        }, DispatcherPriority.Input);
    }

    private void CancelConfirmations()
    {
        UninstallConfirmation.IsVisible = false;
        UninstallAction.IsVisible = true;
        DlcConfirmation.IsVisible = false;
        DlcList.IsEnabled = DlcSearch.IsEnabled = true;
        Dlcs.IsConfirmingRemoval = false;
    }

    private void CancelConfirmationButton_Click(object? sender, RoutedEventArgs e) => CancelConfirmations();

    private async void ShortcutButton_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Game is not { } game) return;

        ActionError.IsOpen = false;
        ShortcutButton.IsLoading = true;
        try
        {
            await CrimsonServices.Get<IGameShortcutManager>()
                .CreateAsync(game, GameShortcutLocation.Desktop, _cancellation.Token);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _log.Warning("GameManageDialog: desktop shortcut for {AppName} failed: {ErrorType}", game.AppName,
                exception.GetType().Name);
            ReportFailure(ActionType.Install, OperationFailureKind.Storage, "desktop_shortcut_failed",
                UiStrings.TheDesktopShortcutCouldNotBeCreated, UiStrings.TryCreatingItAgainFromGameProperties);
        }
        finally
        {
            ShortcutButton.IsLoading = false;
        }
    }

    private void BrowseButton_Click(object? sender, RoutedEventArgs e)
    {
        ActionError.IsOpen = false;
        var folder = ViewModel.Game?.LocalAppState?.InstallPath;
        if (!Directory.Exists(folder))
        {
            ReportFailure(ActionType.Install, OperationFailureKind.Storage, "installation_folder_missing",
                UiStrings.TheInstallationFolderCouldNotBeFound,
                UiStrings.CheckThatTheInstallationFolderIsAvailableAndTryAgain);
            return;
        }

        try
        {
            CrimsonServices.Get<IFolderLauncher>().Open(folder);
        }
        catch (Exception exception)
        {
            _log.Warning("GameManageDialog: could not open the folder of {AppName}: {ErrorType}", AppName,
                exception.GetType().Name);
            ReportFailure(ActionType.Install, OperationFailureKind.Storage, "installation_folder_open_failed",
                UiStrings.TheInstallationFolderCouldNotBeOpened,
                UiStrings.CheckThatTheInstallationFolderIsAvailableAndTryAgain);
        }
    }

    private void VerifyButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        ViewModel.VerifyRepairCommand.Execute(null);
    }

    private void MoveButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        ViewModel.MoveGameCommand.Execute(null);
    }

    private void UninstallButton_Click(object? sender, RoutedEventArgs e)
    {
        UninstallAction.IsVisible = false;
        ShowConfirmation(UninstallConfirmation, CancelUninstallButton);
    }

    private void ConfirmUninstallButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        ViewModel.UninstallCommand.Execute(null);
    }

    private void StoreButton_Click(object? sender, RoutedEventArgs e)
    {
        _storeRequested = true;
        Close();
    }

    private void ApplyDlcButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var plan = Dlcs.GetChangePlan();
            if (plan.Count == 0) return;
            if (plan.All(item => item.Action != ActionType.Uninstall))
            {
                QueueDlcChanges();
                return;
            }

            DlcList.IsEnabled = DlcSearch.IsEnabled = false;
            Dlcs.IsConfirmingRemoval = true;
            ShowConfirmation(DlcConfirmation, CancelDlcButton);
        }
        catch (Exception exception)
        {
            ReportDlcFailure(exception);
        }
    }

    private void ConfirmDlcButton_Click(object? sender, RoutedEventArgs e) => QueueDlcChanges();

    private void QueueDlcChanges()
    {
        ActionError.IsOpen = false;
        try
        {
            Dlcs.ApplyChanges();
            Close();
        }
        catch (Exception exception)
        {
            ReportDlcFailure(exception);
        }
    }

    private void ReportDlcFailure(Exception exception)
    {
        _log.Warning("GameManageDialog: DLC changes could not be queued: {ErrorType}", exception.GetType().Name);
        ReportFailure(ActionType.Install, OperationFailureKind.Unknown, "dlc_changes_failed",
            UiStrings.DLCChangesCouldNotBeQueued, UiStrings.ReopenPropertiesAndTryAgain);
    }

    private void ApplyLanguagesButton_Click(object? sender, RoutedEventArgs e)
    {
        var languages = Languages.SelectedCodes;
        Close();
        ViewModel.ChangeLanguagesCommand.Execute(languages);
    }

    private void ReportFailure(ActionType action, OperationFailureKind kind, string code, string message, string suggestion)
    {
        ActionError.Title = UiStrings.Format(UiStrings.MessageSuggestionFormat, message, suggestion);
        ActionError.IsOpen = true;
        _installs.ReportPreparationFailure(AppName, action, new OperationFailure(kind, code, message, suggestion, false));
    }
}
