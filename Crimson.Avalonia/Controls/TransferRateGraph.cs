using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Crimson.Models;

namespace Crimson.Avalonia.Controls;

/// <summary>
/// Draws the last 60 seconds of download and disk-write rates. Avalonia has no composition-graph
/// equivalent of the WinUI page's hand-built Canvas, so the rendering lives in a custom control.
/// </summary>
public sealed class TransferRateGraph : Control
{
    public static readonly StyledProperty<IReadOnlyList<TransferRateSample>?> SamplesProperty =
        AvaloniaProperty.Register<TransferRateGraph, IReadOnlyList<TransferRateSample>?>(nameof(Samples));

    public static readonly StyledProperty<IBrush?> DownloadBrushProperty =
        AvaloniaProperty.Register<TransferRateGraph, IBrush?>(nameof(DownloadBrush));

    public static readonly StyledProperty<IBrush?> WriteBrushProperty =
        AvaloniaProperty.Register<TransferRateGraph, IBrush?>(nameof(WriteBrush));

    private const double WindowSeconds = 60;
    private static readonly IBrush GridBrush = new SolidColorBrush(Color.Parse("#40808080"));

    static TransferRateGraph()
    {
        AffectsRender<TransferRateGraph>(SamplesProperty, DownloadBrushProperty, WriteBrushProperty);
    }

    public IReadOnlyList<TransferRateSample>? Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public IBrush? DownloadBrush
    {
        get => GetValue(DownloadBrushProperty);
        set => SetValue(DownloadBrushProperty, value);
    }

    public IBrush? WriteBrush
    {
        get => GetValue(WriteBrushProperty);
        set => SetValue(WriteBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var samples = Samples;
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (samples is null || samples.Count == 0 || width <= 0 || height <= 0)
            return;

        var gridPen = new Pen(GridBrush);
        for (var index = 1; index < 4; index++)
        {
            var y = height * index / 4;
            context.DrawLine(gridPen, new Point(0, y), new Point(width, y));
        }

        var peak = Math.Max(
            1d / 1024,
            samples.Max(sample => Math.Max(sample.DownloadMiBPerSecond, sample.WriteMiBPerSecond)));
        var scale = Math.Pow(2, Math.Ceiling(Math.Log2(peak)));

        var barWidth = Math.Clamp(width / WindowSeconds * 0.55, 1, 6);
        var barPen = new Pen(DownloadBrush, barWidth) { LineCap = PenLineCap.Round };
        // Placed by age: the newest sample is at the right edge and the oldest shown is a minute old.
        var now = samples[^1].Seconds;
        double SampleX(int index) => Math.Clamp(1 - (now - samples[index].Seconds) / WindowSeconds, 0, 1) * width;

        for (var index = 0; index < samples.Count; index++)
        {
            var x = SampleX(index);
            var y = height - Math.Clamp(samples[index].DownloadMiBPerSecond / scale, 0, 1) * height;
            context.DrawLine(barPen, new Point(x, height - 1), new Point(x, y));
        }

        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var lineContext = line.Open())
        using (var areaContext = area.Open())
        {
            var first = new Point(SampleX(0), WriteY(samples[0], scale, height));
            lineContext.BeginFigure(first, isFilled: false);
            areaContext.BeginFigure(new Point(first.X, height), isFilled: true);
            areaContext.LineTo(first);

            for (var index = 1; index < samples.Count; index++)
            {
                var point = new Point(SampleX(index), WriteY(samples[index], scale, height));
                lineContext.LineTo(point);
                areaContext.LineTo(point);
            }

            lineContext.EndFigure(isClosed: false);
            areaContext.LineTo(new Point(width, height));
            areaContext.EndFigure(isClosed: true);
        }

        using (context.PushOpacity(0.2))
            context.DrawGeometry(WriteBrush, null, area);
        context.DrawGeometry(null, new Pen(WriteBrush, 1.5), line);
    }

    private static double WriteY(TransferRateSample sample, double scale, double height) =>
        height - Math.Clamp(sample.WriteMiBPerSecond / scale, 0, 1) * height;
}
