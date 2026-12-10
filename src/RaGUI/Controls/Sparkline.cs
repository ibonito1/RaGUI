using System;
using System.Windows;
using System.Windows.Media;

namespace RaGUI.Controls;

/// <summary>
/// A small live throughput chart. <see cref="Values"/> holds (seconds, value) points. The x-axis always fills the
/// width: early on it spans everything so far (at least <see cref="MinSpanSeconds"/>), later the last
/// <see cref="MaxSpanSeconds"/> scroll by, like Task Manager.
/// </summary>
public sealed class Sparkline : FrameworkElement
{
    public const double MinSpanSeconds = 10;
    public const double MaxSpanSeconds = 90;

    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(Point[]), typeof(Sparkline),
        new FrameworkPropertyMetadata(Array.Empty<Point>(), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AverageProperty = DependencyProperty.Register(
        nameof(Average), typeof(double), typeof(Sparkline),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public Point[] Values { get => (Point[])GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    /// <summary>Drawn as a dashed line; 0 hides it.</summary>
    public double Average { get => (double)GetValue(AverageProperty); set => SetValue(AverageProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    // The scale eases towards the peak instead of jumping, so one spike doesn't flatten the rest abruptly.
    private double _scale;

    protected override void OnRender(DrawingContext dc)
    {
        var v = Values;
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        var grid = new Pen(new SolidColorBrush(Color.FromArgb(28, 128, 128, 128)), 1);
        grid.Freeze();
        for (int i = 1; i < 4; i++)
        {
            double y = Math.Round(h * i / 4) + 0.5;
            dc.DrawLine(grid, new Point(0, y), new Point(w, y));
        }
        if (v is null || v.Length < 2) return;

        double tEnd = v[v.Length - 1].X;
        double span = Math.Min(MaxSpanSeconds, Math.Max(MinSpanSeconds, tEnd - v[0].X));
        double tStart = tEnd - span;

        double max = 0;
        foreach (var p in v) if (p.X >= tStart) max = Math.Max(max, p.Y);
        max = Math.Max(max, Average);
        if (max <= 0) max = 1;
        max *= 1.15;
        _scale = _scale <= 0 || max > _scale ? max : _scale + (max - _scale) * 0.1;

        Point Map(Point p) => new((p.X - tStart) / span * w, h - Math.Min(p.Y / _scale, 1) * (h - 2) - 1);

        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var g = line.Open())
        using (var a = area.Open())
        {
            bool started = false;
            for (int i = 0; i < v.Length; i++)
            {
                if (v[i].X < tStart && i + 1 < v.Length && v[i + 1].X < tStart) continue;
                var p = Map(v[i]);
                if (!started)
                {
                    a.BeginFigure(new Point(p.X, h), true, true);
                    g.BeginFigure(p, false, false);
                    started = true;
                }
                else g.LineTo(p, true, true);
                a.LineTo(p, true, true);
            }
            if (started) a.LineTo(new Point(Map(v[v.Length - 1]).X, h), true, true);
        }
        line.Freeze();
        area.Freeze();

        var color = (Stroke as SolidColorBrush)?.Color ?? Colors.DodgerBlue;
        var fill = new LinearGradientBrush(Color.FromArgb(90, color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B), 90);
        fill.Freeze();
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
        dc.DrawGeometry(fill, null, area);
        var pen = new Pen(Stroke, 2) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, line);
        if (Average > 0)
        {
            double ay = Math.Round(h - Math.Min(Average / _scale, 1) * (h - 2) - 1) + 0.5;
            var dash = new Pen(new SolidColorBrush(Color.FromArgb(150, color.R, color.G, color.B)), 1) { DashStyle = new DashStyle(new double[] { 4, 4 }, 0) };
            dash.Freeze();
            dc.DrawLine(dash, new Point(0, ay), new Point(w, ay));
        }
        dc.Pop();
    }
}
