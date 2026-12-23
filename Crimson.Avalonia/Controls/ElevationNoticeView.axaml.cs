using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Crimson.Resources;
using TKCode.Arc;

namespace Crimson.Avalonia.Controls;

/// <summary>Explains an upcoming Windows administrator prompt and opens it after a short countdown.</summary>
public partial class ElevationNoticeView : UserControl
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan CountdownTime = TimeSpan.FromSeconds(3);

    private readonly DispatcherTimer _timer = new() { Interval = Tick };
    private TimeSpan _remaining = CountdownTime;

    public event Action? ContinueRequested;
    public event Action? CancelRequested;

    public ElevationNoticeView(IReadOnlyList<string> reasons)
    {
        InitializeComponent();
        Reasons.ItemsSource = reasons;
        ShowRemaining();
        _timer.Tick += (_, _) =>
        {
            _remaining -= Tick;
            if (_remaining > TimeSpan.Zero) ShowRemaining();
            else Continue();
        };
    }

    /// <summary>The Windows prompt is open; its answer decides, so the notice cannot be dismissed.</summary>
    public bool IsWaiting { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
        ContinueButton.Focus();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public void ShowNotApproved(bool declined)
    {
        IsWaiting = false;
        Waiting.IsVisible = false;
        Status.Tone = declined ? AlertTone.Warning : AlertTone.Danger;
        Status.Title = declined ? UiStrings.ElevationNoticeDeclinedTitle : UiStrings.ElevationNoticeFailedTitle;
        Status.IsOpen = true;
        ContinueText.Text = UiStrings.ElevationNoticeRetry;
        ContinueButton.IsEnabled = CancelButton.IsEnabled = true;
    }

    /// <summary>Call before closing after an approved prompt.</summary>
    public void StopWaiting() => IsWaiting = false;

    private void ShowRemaining()
    {
        CountdownText.Text = UiStrings.Format(UiStrings.ElevationNoticeCountdownFormat,
            (int)Math.Ceiling(_remaining.TotalSeconds));
        CountdownBar.Value = _remaining / CountdownTime;
    }

    private void Continue()
    {
        if (IsWaiting) return;
        _timer.Stop();
        IsWaiting = true;
        Countdown.IsVisible = false;
        Waiting.IsVisible = true;
        Status.IsOpen = false;
        ContinueButton.IsEnabled = CancelButton.IsEnabled = false;
        ContinueRequested?.Invoke();
    }

    private void ContinueButton_Click(object? sender, RoutedEventArgs e) => Continue();

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => CancelRequested?.Invoke();
}
