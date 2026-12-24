using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Crimson.Core;
using Crimson.Models;
using Crimson.Resources;
using Serilog;

namespace Crimson.Avalonia.Services;

/// <summary>Runs a failed operation's copy and report actions; the pressed button tells how it went.</summary>
internal static class OperationDiagnosticButtons
{
    public static async Task CopyAsync(Button button, OperationSnapshot operation, ILogger log)
    {
        if (TopLevel.GetTopLevel(button)?.Clipboard is not { } clipboard) return;

        // Only builds the text here: waiting for the clipboard on the UI thread could block it for good.
        string? diagnostics = null;
        var copied = OperationDiagnosticActions.TryCopy(operation, text => diagnostics = text, log);
        try
        {
            if (copied) await clipboard.SetTextAsync(diagnostics);
        }
        catch (Exception exception)
        {
            log.Warning("Diagnostics could not be copied: {ErrorType}", exception.GetType().Name);
            copied = false;
        }

        button.Content = copied ? UiStrings.Copied : RetryLabel(UiStrings.CopyDiagnostics);
    }

    public static async Task<bool> ReportAsync(Button button, OperationSnapshot operation, ILogger log)
    {
        if (TopLevel.GetTopLevel(button) is not { } topLevel) return false;

        button.IsEnabled = false;
        var opened = await OperationDiagnosticActions.TryReportAsync(operation, topLevel.Launcher.LaunchUriAsync, log);
        button.Content = opened ? UiStrings.ReportProblem : RetryLabel(UiStrings.ReportProblem);
        ToolTip.SetTip(button, opened ? null : UiStrings.TheReportPageCouldNotBeOpenedErrorCodeReportOpenFailed);
        button.IsEnabled = true;
        return opened;
    }

    private static string RetryLabel(string action) =>
        UiStrings.Format(UiStrings.TitleDetailFormat, action, UiStrings.TryAgain);
}
