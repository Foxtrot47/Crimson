using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Crimson.Avalonia.Controls;

/// <summary>
/// Eases mouse-wheel scrolling in every scroll viewer. Fractional wheel input comes from touchpads and
/// high-resolution wheels, which are smooth already, and keeps Avalonia's direct scrolling.
/// </summary>
public static class SmoothScroll
{
    /// <summary>Distance of one wheel notch, the same as Avalonia's own.</summary>
    private const double NotchDistance = 50;

    /// <summary>Time in which the remaining distance falls to about a third.</summary>
    private const double TimeConstantMs = 70;

    private static readonly ConditionalWeakTable<ScrollViewer, Glide> Glides = new();

    /// <summary>Handles the wheel at the window, ahead of the scroll viewers' own handling.</summary>
    public static void Enable() =>
        InputElement.PointerWheelChangedEvent.AddClassHandler<TopLevel>(OnWheel, RoutingStrategies.Tunnel);

    /// <summary>Glides by a distance, added to any glide still under way.</summary>
    public static void ScrollBy(ScrollViewer viewer, Vector distance)
    {
        if (TopLevel.GetTopLevel(viewer) is { } topLevel)
            Glides.GetValue(viewer, static key => new Glide(key)).Add(topLevel, distance);
    }

    private static void OnWheel(TopLevel topLevel, PointerWheelEventArgs e)
    {
        if (e.Handled || e.KeyModifiers.HasFlag(KeyModifiers.Control) || !IsWholeNotches(e.Delta)) return;

        var distance = -e.Delta * NotchDistance;
        for (var visual = e.Source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is not ScrollViewer viewer || !CanScroll(viewer, distance)) continue;
            if (ScrollsByItem(viewer)) return;

            ScrollBy(viewer, distance);
            e.Handled = true;
            return;
        }
    }

    private static bool IsWholeNotches(Vector delta) => double.IsInteger(delta.X) && double.IsInteger(delta.Y);

    /// <summary>Item-based scrolling counts in items, not pixels.</summary>
    private static bool ScrollsByItem(ScrollViewer viewer) =>
        viewer.Presenter is ScrollContentPresenter { Child: ILogicalScrollable { IsLogicalScrollEnabled: true } };

    private static bool CanScroll(ScrollViewer viewer, Vector distance)
    {
        var from = Glides.TryGetValue(viewer, out var glide) ? glide.Destination : viewer.Offset;
        var to = Clamp(viewer, from + distance);
        return Math.Abs(to.X - from.X) >= 1 || Math.Abs(to.Y - from.Y) >= 1;
    }

    private static Vector Clamp(ScrollViewer viewer, Vector offset) => new(
        Math.Clamp(offset.X, 0, Math.Max(0, viewer.Extent.Width - viewer.Viewport.Width)),
        Math.Clamp(offset.Y, 0, Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height)));

    private sealed class Glide(ScrollViewer viewer)
    {
        private Vector _target;
        private Vector _written;
        private TimeSpan? _lastFrame;
        private bool _running;

        /// <summary>Where the viewer will come to rest.</summary>
        public Vector Destination => _running ? _target : viewer.Offset;

        public void Add(TopLevel topLevel, Vector distance)
        {
            _target = Clamp(viewer, Destination + distance);
            if (_running) return;

            _running = true;
            _written = viewer.Offset;
            _lastFrame = null;
            topLevel.RequestAnimationFrame(OnFrame);
        }

        private void OnFrame(TimeSpan now)
        {
            // Something else moved the content (a dragged scroll bar, a key, navigation): it wins.
            if (viewer.Offset != _written || TopLevel.GetTopLevel(viewer) is not { } topLevel)
            {
                _running = false;
                return;
            }

            var elapsed = _lastFrame is { } last ? (now - last).TotalMilliseconds : 1000.0 / 60;
            _lastFrame = now;
            _target = Clamp(viewer, _target);

            var remaining = _target - viewer.Offset;
            if (remaining.Length < 0.5)
            {
                viewer.Offset = _target;
                _running = false;
                return;
            }

            viewer.Offset += remaining * (1 - Math.Exp(-elapsed / TimeConstantMs));
            _written = viewer.Offset;
            topLevel.RequestAnimationFrame(OnFrame);
        }
    }
}
