using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Crimson.Avalonia.Services;
using Crimson.Core;
using TKCode.Arc;

namespace Crimson.Avalonia.Controls;

/// <summary>
/// Shows the current <see cref="NotificationService"/> message. It never activates a window, moves
/// focus or blocks the page, and pauses the timeout while the pointer or focus is on it.
/// </summary>
public partial class NotificationHost : UserControl
{
    private readonly NotificationService _service = CrimsonServices.Get<NotificationService>();
    private Window? _window;
    private AppNotification? _displayed;

    public NotificationHost()
    {
        InitializeComponent();
        NotificationPopup.PlacementTarget = this;
        Message.Dismissed += (_, _) => _service.Dismiss(_displayed);
        Surface.PointerEntered += (_, _) => UpdatePause();
        Surface.PointerExited += (_, _) => UpdatePause();
        Surface.GotFocus += (_, _) => UpdatePause();
        Surface.LostFocus += (_, _) => UpdatePause();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _service.Changed += OnNotificationChanged;
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null) _window.PropertyChanged += OnWindowPropertyChanged;
        Apply(_service.Current);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _service.Changed -= OnNotificationChanged;
        if (_window is not null) _window.PropertyChanged -= OnWindowPropertyChanged;
        _window = null;
        NotificationPopup.IsOpen = false;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnNotificationChanged(AppNotification? notification) => Dispatcher.UIThread.Post(() =>
    {
        if (_window is not null && ReferenceEquals(notification, _service.Current))
            Apply(notification);
    });

    // The popup is its own window, so it would stay on screen after the shell hides to the tray.
    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdatePopup();
    }

    private void Apply(AppNotification? notification)
    {
        _displayed = notification;
        if (notification is not null)
        {
            Message.Title = notification.Title;
            Detail.Text = notification.Message;
            Message.Tone = notification.Severity switch
            {
                NotificationSeverity.Success => AlertTone.Success,
                NotificationSeverity.Warning => AlertTone.Warning,
                NotificationSeverity.Error => AlertTone.Danger,
                _ => AlertTone.Info
            };
            Message.IsOpen = true;
        }

        UpdatePopup();
        UpdatePause();
    }

    private void UpdatePopup() => NotificationPopup.IsOpen =
        _displayed is not null && _window is { IsVisible: true, WindowState: not WindowState.Minimized };

    private void UpdatePause()
    {
        if (_displayed is null) return;
        if (Surface.IsPointerOver || Surface.IsKeyboardFocusWithin) _service.Pause(_displayed);
        else _service.Resume(_displayed);
    }
}
