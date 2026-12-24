using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Crimson.Avalonia.Controls;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Resources;
using Serilog;

namespace Crimson.Avalonia.Services;

/// <summary>Shows <see cref="ElevationNotice"/> requests, which come from background install and launch work.</summary>
public sealed class ElevationNoticePresenter
{
    private readonly MainWindow _owner;
    private readonly DialogCoordinator _dialogs;
    private readonly ILogger _log;

    public ElevationNoticePresenter(MainWindow owner, ElevationNotice notice, DialogCoordinator dialogs, ILogger log)
    {
        _owner = owner;
        _dialogs = dialogs;
        _log = log;
        notice.Presenter = (reasons, elevate, token) =>
            Dispatcher.UIThread.InvokeAsync(() => ShowAsync(reasons, elevate, token));
    }

    private async Task ShowAsync(IReadOnlyList<string> reasons, Func<ElevationOutcome> elevate, CancellationToken token)
    {
        var answered = false;
        var view = new ElevationNoticeView(reasons);

        void Close()
        {
            if (!view.IsWaiting) _owner.CloseModal(view);
        }

        async void Elevate()
        {
            ElevationOutcome outcome;
            try
            {
                // Opening the prompt blocks until the person answers it.
                outcome = await Task.Run(elevate);
            }
            catch (Exception exception)
            {
                _log.Error(exception, "Administrator prompt could not be opened");
                outcome = ElevationOutcome.Failed;
            }

            answered = outcome == ElevationOutcome.Approved;
            if (answered || token.IsCancellationRequested)
            {
                view.StopWaiting();
                Close();
            }
            else
            {
                view.ShowNotApproved(outcome == ElevationOutcome.Declined);
            }
        }

        view.ContinueRequested += Elevate;
        view.CancelRequested += Close;
        await _dialogs.ShowAsync(async () =>
        {
            _owner.ShowFromTray();
            await using var registration = token.Register(() => Dispatcher.UIThread.Post(Close));
            await _owner.ShowModalAsync(UiStrings.ElevationNoticeTitle, view, canClose: () => !view.IsWaiting);
        }, token);
        if (!answered) token.ThrowIfCancellationRequested();
    }
}
