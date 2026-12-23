using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.Utils;
using Serilog;
using ArcButton = TKCode.Arc.Button;
using ArcButtonVariant = TKCode.Arc.ButtonVariant;

namespace Crimson.Avalonia.Services;

/// <summary>
/// Asks which copy to keep when local and cloud saves diverge. Sources call this from background
/// launch and exit paths; anything but an explicit choice resolves to "skip", which changes nothing.
/// </summary>
public sealed class CloudSaveConflictPresenter : IDisposable
{
    private readonly MainWindow _owner;
    private readonly ICloudSaveConflictSource[] _sources;
    private readonly LauncherLibrary _library;
    private readonly DialogCoordinator _dialogs;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _lifetime = new();

    public CloudSaveConflictPresenter(
        MainWindow owner,
        IEnumerable<ICloudSaveConflictSource> sources,
        LauncherLibrary library,
        DialogCoordinator dialogs,
        ILogger log)
    {
        _owner = owner;
        _sources = [.. sources];
        _library = library;
        _dialogs = dialogs;
        _log = log;
        foreach (var source in _sources)
            source.ConflictResolver = ResolveAsync;
    }

    private async Task<CloudSaveResolution> ResolveAsync(CloudSaveConflict conflict)
    {
        try
        {
            // The sync holds its gate until this returns, so closing the shell must release it.
            return await Dispatcher.UIThread.InvokeAsync(() => ShowAsync(conflict)).WaitAsync(_lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return CloudSaveResolution.Skip;
        }
        catch (Exception exception)
        {
            _log.Error(exception, "Cloud save conflict dialog could not be shown");
            return CloudSaveResolution.Skip;
        }
    }

    private async Task<CloudSaveResolution> ShowAsync(CloudSaveConflict conflict)
    {
        // Kept here rather than read from the dialog host, whose last result outlives a dismissal.
        var resolution = CloudSaveResolution.Skip;

        ArcButton CreateChoice(string text, CloudSaveResolution choice, ArcButtonVariant variant)
        {
            var button = new ArcButton { Content = text, Variant = variant };
            button.Click += (_, _) =>
            {
                resolution = choice;
                _owner.CloseModal();
            };
            return button;
        }

        var localNewer = conflict.LocalTimestampUtc > conflict.RemoteTimestampUtc;
        var body = new StackPanel
        {
            Spacing = 12,
            MaxWidth = 480,
            Children =
            {
                CreateText(UiStrings.CloudSaveConflictMessage),
                CreateText(FormatCopy(UiStrings.CloudSaveLocalCopyFormat,
                    conflict.LocalSizeBytes, conflict.LocalTimestampUtc, localNewer)),
                CreateText(FormatCopy(UiStrings.CloudSaveCloudCopyFormat,
                    conflict.RemoteSizeBytes, conflict.RemoteTimestampUtc, !localNewer)),
                CreateText(UiStrings.CloudSaveConflictPrompt, FontWeight.SemiBold),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children =
                    {
                        CreateChoice(UiStrings.KeepCloudSaves, CloudSaveResolution.KeepCloud, ArcButtonVariant.Secondary),
                        CreateChoice(UiStrings.KeepLocalSaves, CloudSaveResolution.KeepLocal, ArcButtonVariant.Secondary),
                        CreateChoice(UiStrings.SkipCloudSync, CloudSaveResolution.Skip, ArcButtonVariant.Ghost)
                    }
                }
            }
        };

        var title = UiStrings.CloudSaveConflictTitle;
        if (_library.GetGameInfo(conflict.AppName)?.AppTitle is { Length: > 0 } gameTitle)
            title = UiStrings.Format(UiStrings.TitleDetailFormat, gameTitle, title);

        await _dialogs.ShowAsync(() =>
        {
            // Hidden to the tray, the dialog would wait for input nobody can give.
            _owner.ShowFromTray();
            return _owner.ShowModalAsync(title, body);
        }, _lifetime.Token);
        return resolution;
    }

    private static TextBlock CreateText(string text, FontWeight weight = FontWeight.Normal) => new()
    {
        Text = text,
        FontWeight = weight,
        TextWrapping = TextWrapping.Wrap
    };

    private static string FormatCopy(string format, long sizeBytes, DateTimeOffset timestampUtc, bool isNewer)
    {
        var size = sizeBytes >= 0 ? SizeFormatter.Format(sizeBytes) : UiStrings.CloudSaveSizeUnknown;
        var line = UiStrings.Format(format, size, timestampUtc.ToLocalTime().ToString("g"));
        return isNewer ? line + UiStrings.CloudSaveNewerSuffix : line;
    }

    public void Dispose()
    {
        foreach (var source in _sources)
            source.ConflictResolver = null;
        _lifetime.Cancel();
    }
}
