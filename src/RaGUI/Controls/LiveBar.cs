using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace RaGUI.Controls;

/// <summary>
/// The main progress bar of the copy screen. It glides to each new value instead of stepping, and while
/// <see cref="IsActive"/> a soft highlight sweeps along the filled part, so the user can see it's working even
/// when the percentage barely moves.
/// </summary>
public sealed class LiveBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(LiveBar), new PropertyMetadata(0.0, OnValueChanged));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(LiveBar), new PropertyMetadata(false, OnIsActiveChanged));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(LiveBar), new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
        nameof(Track), typeof(Brush), typeof(LiveBar), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty ShownProperty = DependencyProperty.Register(
        "Shown", typeof(double), typeof(LiveBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        "Phase", typeof(double), typeof(LiveBar), new FrameworkPropertyMetadata(-1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>0–100.</summary>
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    public LiveBar()
    {
        AutomationProperties.SetName(this, "Copy progress");
        Loaded += (_, _) => UpdateSweep();
        Unloaded += (_, _) => BeginAnimation(PhaseProperty, null);
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bar = (LiveBar)d;
        var to = Math.Max(0, Math.Min(100, (double)e.NewValue));
        // Glide over about one refresh interval, so 150 ms updates read as continuous motion.
        bar.BeginAnimation(ShownProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(to < (double)bar.GetValue(ShownProperty) ? 0 : 220)),
            HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((LiveBar)d).UpdateSweep();

    private void UpdateSweep()
    {
        if (IsActive && IsLoaded)
            BeginAnimation(PhaseProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever });
        else
        {
            BeginAnimation(PhaseProperty, null);
            SetValue(PhaseProperty, -1.0);
        }
    }

    protected override Size MeasureOverride(Size available) => new(0, 6);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = h / 2;
        dc.DrawRoundedRectangle(Track, null, new Rect(0, 0, w, h), r, r);

        double fw = w * (double)GetValue(ShownProperty) / 100;
        if (fw <= 0) return;
        var fillRect = new Rect(0, 0, Math.Max(fw, h), h);
        dc.DrawRoundedRectangle(Fill, null, fillRect, r, r);

        double phase = (double)GetValue(PhaseProperty);
        if (phase < 0) return;
        // A highlight band that travels from before the start to past the end of the filled part.
        double band = Math.Max(48, Math.Min(160, fillRect.Width * 0.4));
        double x = -band + phase * (fillRect.Width + band);
        var sweep = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(x, 0),
            EndPoint = new Point(x + band, 0),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 0),
                new GradientStop(Color.FromArgb(110, 255, 255, 255), 0.5),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
            },
        };
        sweep.Freeze();
        dc.PushClip(new RectangleGeometry(fillRect, r, r));
        dc.DrawRectangle(sweep, null, fillRect);
        dc.Pop();
    }
}
