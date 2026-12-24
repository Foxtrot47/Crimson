using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.ViewModels;
using Serilog;

namespace Crimson.Avalonia.Controls;

public partial class AppInstallDialog : UserControl
{
    private readonly DialogCoordinator _dialogs;
    private readonly LauncherInstaller _installs;
    private readonly ILogger _log;
    private CancellationTokenSource? _initializationCancellation;
    private MainWindow? _owner;

    public AppInstallDialogViewModel ViewModel { get; }

    public AppInstallDialog()
    {
        InitializeComponent();

        ViewModel = CrimsonServices.Get<AppInstallDialogViewModel>();
        DataContext = ViewModel;
        _dialogs = CrimsonServices.Get<DialogCoordinator>();
        _installs = CrimsonServices.Get<LauncherInstaller>();
        _log = CrimsonServices.Get<ILogger>();

        ViewModel.RequestClose += OnRequestClose;
        ViewModel.FolderPickerRequested += ShowFolderPickerAsync;
    }

    public async Task ShowAsync(LauncherGame game, MainWindow owner)
    {
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _initializationCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();

        _owner = owner;
        // The dialog host does not limit its height; without this, alerts push the title off the window.
        Layout.MaxHeight = owner.Bounds.Height - 200;

        Task initialization = Task.CompletedTask;
        try
        {
            initialization = ObserveInitializationAsync(
                ViewModel.InitializeAsync(game, cancellation.Token),
                cancellation.Token,
                game.AppName);

            await _dialogs.ShowAsync(
                () => owner.ShowModalAsync(UiStrings.InstallationOptions, this),
                cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _log.Error("AppInstallDialog could not be shown: {ErrorType}", exception.GetType().Name);
            _installs.ReportPreparationFailure(game.AppName, ActionType.Install, exception);
        }
        finally
        {
            _owner = null;

            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _initializationCancellation, null, cancellation),
                    cancellation))
            {
                cancellation.Cancel();
                cancellation.Dispose();
            }

            ViewModel.InvalidateInitialization();
            await initialization;
        }
    }

    private async Task ObserveInitializationAsync(
        Task initialization,
        CancellationToken cancellationToken,
        string appName)
    {
        try
        {
            await initialization;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _log.Error("AppInstallDialog initialization failed: {ErrorType}", exception.GetType().Name);
            _installs.ReportPreparationFailure(appName, ActionType.Install, exception);
            OnRequestClose();
        }
    }

    private void OnRequestClose()
    {
        _initializationCancellation?.Cancel();
        _owner?.CloseModal();
    }

    private async Task<string> ShowFolderPickerAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return string.Empty;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            Title = UiStrings.InstallLocation
        });

        return folders.FirstOrDefault()?.TryGetLocalPath() ?? string.Empty;
    }

    public void Cleanup()
    {
        var cancellation = Interlocked.Exchange(ref _initializationCancellation, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
        ViewModel.InvalidateInitialization();
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.FolderPickerRequested -= ShowFolderPickerAsync;
    }
}
