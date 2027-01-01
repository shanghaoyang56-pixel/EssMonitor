using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace EssMonitor.App.Controls;

/// <summary>能量流向线：有功率时虚线沿流向移动，没有功率时是一条灰线。</summary>
public sealed class FlowLine : FrameworkElement
{
    private const double Period = 4; // 一段虚线加间隔，单位是线宽

    public static readonly DependencyProperty FlowProperty = DependencyProperty.Register(nameof(Flow), typeof(int), typeof(FlowLine),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((FlowLine)d).Animate()));
    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(nameof(Brush), typeof(Brush), typeof(FlowLine),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(nameof(Track), typeof(Brush), typeof(FlowLine),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty OffsetProperty = DependencyProperty.Register(nameof(Offset), typeof(double), typeof(FlowLine),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public FlowLine()
    {
        Height = 14;
        IsVisibleChanged += (_, _) => Animate(); // 不在当前页时停掉动画，不占 CPU
    }

    /// <summary>1 向右，-1 向左，0 没有功率。</summary>
    public int Flow { get => (int)GetValue(FlowProperty); set => SetValue(FlowProperty, value); }
    public Brush? Brush { get => (Brush?)GetValue(BrushProperty); set => SetValue(BrushProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    private double Offset => (double)GetValue(OffsetProperty);

    protected override void OnRender(DrawingContext dc)
    {
        var y = ActualHeight / 2;
        var (left, right) = (new Point(0, y), new Point(ActualWidth, y));
        if (Flow == 0)
        {
            dc.DrawLine(new Pen(Track, 2), left, right);
            return;
        }

        dc.DrawLine(new Pen(Brush, 3) { DashStyle = new DashStyle([2, 2], Offset), DashCap = PenLineCap.Flat }, left, right);
        var (tip, back) = Flow > 0 ? (ActualWidth, -9.0) : (0.0, 9.0);
        var arrow = new PathFigure(new Point(tip, y), [new LineSegment(new Point(tip + back, y - 6), false), new LineSegment(new Point(tip + back, y + 6), false)], true);
        dc.DrawGeometry(Brush, null, new PathGeometry([arrow]));
    }

    private void Animate()
    {
        if (Flow == 0 || !IsVisible)
        {
            BeginAnimation(OffsetProperty, null);
            return;
        }

        var animation = new DoubleAnimation(0, Flow > 0 ? -Period : Period, TimeSpan.FromSeconds(0.7)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(animation, 20);
        BeginAnimation(OffsetProperty, animation);
    }
}
