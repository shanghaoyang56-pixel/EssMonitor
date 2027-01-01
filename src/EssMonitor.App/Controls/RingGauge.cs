using System.Windows;
using System.Windows.Media;

namespace EssMonitor.App.Controls;

/// <summary>圆环进度，用来显示 SOC。</summary>
public sealed class RingGauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = Register<double>(nameof(Value), 0.0);
    public static readonly DependencyProperty BrushProperty = Register<Brush?>(nameof(Brush), null);
    public static readonly DependencyProperty TrackProperty = Register<Brush?>(nameof(Track), null);
    public static readonly DependencyProperty ThicknessProperty = Register<double>(nameof(Thickness), 10.0);

    /// <summary>0–100。</summary>
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public Brush? Brush { get => (Brush?)GetValue(BrushProperty); set => SetValue(BrushProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

    private static DependencyProperty Register<T>(string name, T value) => DependencyProperty.Register(name, typeof(T), typeof(RingGauge),
        new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext dc)
    {
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = (Math.Min(ActualWidth, ActualHeight) - Thickness) / 2;
        if (radius <= 0)
        {
            return;
        }

        dc.DrawEllipse(null, new Pen(Track, Thickness), center, radius, radius);
        var ratio = double.IsFinite(Value) ? Math.Clamp(Value / 100, 0, 1) : 0;
        var pen = new Pen(Brush, Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (ratio >= 0.999)
        {
            dc.DrawEllipse(null, pen, center, radius, radius); // 起点和终点重合时画不出圆弧
        }
        else if (ratio > 0.001)
        {
            var angle = ratio * 2 * Math.PI;
            var end = new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
            var figure = new PathFigure(new Point(center.X, center.Y - radius),
                [new ArcSegment(end, new Size(radius, radius), 0, ratio > 0.5, SweepDirection.Clockwise, true)], false);
            dc.DrawGeometry(null, pen, new PathGeometry([figure]));
        }
    }
}
