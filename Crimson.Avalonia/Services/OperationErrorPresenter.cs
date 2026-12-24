using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Resources;
using Serilog;
using ArcButton = TKCode.Arc.Button;
using ArcButtonVariant = TKCode.Arc.ButtonVariant;

namespace Crimson.Avalonia.Services;

/// <summary>
/// Shows queued operation-error dialogs. Only operations flagged with
/// <see cref="OperationSnapshot.ShowErrorDialog"/> are modalized; secondary notices stay inline.
/// </summary>
public sealed class OperationErrorPresenter : IDisposable
{
    private readonly Window _owner;
    private readonly LauncherInstaller _installManager;
    private readonly LauncherLibrary _library;
    private readonly DialogCoordinator _dialogs;
    private readonly ILogger _log;
    private bool _disposed;

    public OperationErrorPresenter(Window owner, LauncherInstaller installManager, LauncherLibrary library,
        DialogCoordinator dialogs, ILogger log)
    {
        _owner = owner;
        _installManager = installManager;
        _library = library;
        _dialogs = dialogs;
        _log = log;
        _installManager.OperationError += OnOperationError;
    }

    private void OnOperationError(OperationSnapshot operation)
    {
        if (!operation.ShowErrorDialog || operation.Failure is not { } failure)
            return;

        Dispatcher.UIThread.Post(() => _ = ShowAsync(operation, failure));
    }

    private async Task ShowAsync(OperationSnapshot operation, OperationFailure failure)
    {
        if (_disposed) return;
        if (_owner is not Crimson.Avalonia.Views.MainWindow mainWindow)
            return;

        var copy = new ArcButton
        {
            Content = UiStrings.CopyDiagnostics,
            Variant = ArcButtonVariant.Secondary
        };
        copy.Click += async (_, _) => await OperationDiagnosticButtons.CopyAsync(copy, operation, _log);

        var reportFailure = new TextBlock
        {
            Text = UiStrings.TheReportPageCouldNotBeOpenedErrorCodeReportOpenFailed,
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            IsVisible = false
        };
        var report = new ArcButton
        {
            Content = UiStrings.ReportProblem,
            Variant = ArcButtonVariant.Secondary
        };
        report.Click += async (_, _) =>
            reportFailure.IsVisible = !await OperationDiagnosticButtons.ReportAsync(report, operation, _log);

        var close = new ArcButton
        {
            Content = UiStrings.Close,
            Variant = ArcButtonVariant.Ghost
        };
        close.Click += (_, _) => mainWindow.CloseModal();

        var actions = new StackPanel
        {
            Orientation = global::Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
            Children = { copy, report, close }
        };

        var body = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = UiStrings.Format(
                        UiStrings.MessageSuggestionFormat,
                        failure.Message,
                        failure.SuggestedAction),
                    TextWrapping = global::Avalonia.Media.TextWrapping.Wrap
                },
                new SelectableTextBlock
                {
                    Text = UiStrings.Format(UiStrings.ErrorCodeFormat, failure.Code),
                    FontSize = 12,
                    Opacity = 0.75,
                    TextWrapping = global::Avalonia.Media.TextWrapping.Wrap
                },
                reportFailure,
                actions
            }
        };

        var title = UiStrings.Format(UiStrings.OperationErrorFormat, OperationPresenter.GetActionLabel(operation.Action));
        if (_library.GetGameInfo(operation.AppName)?.AppTitle is { Length: > 0 } gameTitle)
            title = UiStrings.Format(UiStrings.TitleDetailFormat, gameTitle, title);

        try
        {
            await _dialogs.ShowAsync(() => mainWindow.ShowModalAsync(title, body));
        }
        catch (Exception exception)
        {
            _log.Warning(exception, "Operation error dialog could not be shown");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _installManager.OperationError -= OnOperationError;
    }
}
