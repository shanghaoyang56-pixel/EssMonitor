using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EssMonitor.Core.Models;
using ScottPlot;

namespace EssMonitor.App.Views;

/// <summary>一条曲线。Color 是主题里的颜色名；Baseline 有值时填充曲线到基线之间的区域，NaN 表示填到图底。</summary>
public sealed record TrendSeries(string Name, string Color, string Format, Func<EssSample, double> Value, double? Baseline = null);

public sealed record LegendItem(string Name, System.Windows.Media.Brush Brush, string Value);

/// <summary>一张趋势图卡片：标题、图例和当前值、曲线；没有数据时显示提示而不是空坐标轴。</summary>
public partial class TrendChart : UserControl
{
    public TrendChart() => InitializeComponent();

    public string Title { get => TitleText.Text; set => TitleText.Text = value; }

    public string EmptyMessage { get => EmptyText.Text; set => EmptyText.Text = value; }

    public void Show(IReadOnlyList<EssSample> samples, double minimumSpan, params TrendSeries[] series)
    {
        var plot = Plot.Plot;
        plot.Clear();
        var legend = new List<LegendItem>();
        double low = double.MaxValue, high = double.MinValue;
        var lines = new List<(ScottPlot.Plottables.Scatter Line, double Baseline)>();
        foreach (var s in series)
        {
            // 电表离线的时刻没有数据（NaN），画图时跳过。
            var points = samples.Select(p => (X: p.Time.LocalDateTime.ToOADate(), Y: s.Value(p))).Where(p => !double.IsNaN(p.Y)).ToArray();
            if (points.Length == 0)
            {
                continue;
            }

            var y = points.Select(p => p.Y).ToArray();
            (low, high) = (Math.Min(low, y.Min()), Math.Max(high, y.Max()));
            var color = ChartStyle.Get(s.Color);
            var line = plot.Add.ScatterLine(points.Select(p => p.X).ToArray(), y, color);
            line.LineWidth = 2;
            if (s.Baseline is { } baseline)
            {
                lines.Add((line, baseline));
            }

            legend.Add(new LegendItem(s.Name, (System.Windows.Media.Brush)FindResource(s.Color), y[^1].ToString(s.Format)));
        }

        Legend.ItemsSource = legend;
        var empty = legend.Count == 0;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Plot.Visibility = empty ? Visibility.Hidden : Visibility.Visible;
        ChartStyle.Apply(plot);
        if (empty)
        {
            return;
        }

        plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.DateTimeAutomatic
        {
            LabelFormatter = samples[^1].Time - samples[0].Time > TimeSpan.FromHours(12) ? t => t.ToString("MM-dd HH:mm") : t => t.ToString("HH:mm:ss"),
        };

        // 数据几乎不变时也保留最小量程，避免把噪声放大成剧烈波动。
        var padding = Math.Max((minimumSpan - (high - low)) / 2, (high - low) * 0.12);
        var start = samples[0].Time.LocalDateTime.ToOADate();
        var span = Math.Max(samples[^1].Time.LocalDateTime.ToOADate() - start, 1.0 / 1440); // 至少显示 1 分钟
        plot.Axes.SetLimits(start, start + span, low - padding, high + padding);
        foreach (var (line, baseline) in lines)
        {
            line.FillY = true;
            line.FillYValue = double.IsNaN(baseline) ? low - padding : baseline;
            line.FillYColor = line.Color.WithAlpha(0.14);
        }

        Plot.Refresh();
    }
}
