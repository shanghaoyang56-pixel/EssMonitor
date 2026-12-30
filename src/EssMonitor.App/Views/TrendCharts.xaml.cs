using System.Windows.Controls;
using EssMonitor.Core.Models;
using ScottPlot;
using ScottPlot.WPF;

namespace EssMonitor.App.Views;

/// <summary>
/// 四张趋势图：功率、SOC、单体电压极值、温度极值。实时页用 Append 滚动显示最近 10 分钟，历史页用 Load 显示整段。
/// 数据每秒才来一次，所以每次直接用当前窗口重画，不需要维护增量曲线。
/// </summary>
public partial class TrendCharts : UserControl
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static readonly Color Blue = Color.FromHex("#1D6FD8");
    private static readonly Color Green = Color.FromHex("#1E9E5A");
    private static readonly Color Red = Color.FromHex("#D9552C");
    private static readonly Color Orange = Color.FromHex("#D98A1E");
    private static readonly Color Cyan = Color.FromHex("#2A93B8");

    private readonly List<EssSample> _samples = [];

    public TrendCharts()
    {
        InitializeComponent();
        Draw();
    }

    public void Append(IReadOnlyList<EssSample> samples)
    {
        _samples.AddRange(samples);
        var cutoff = _samples[^1].Time - Window;
        _samples.RemoveAll(s => s.Time < cutoff);
        Draw();
    }

    public void Load(IReadOnlyList<EssSample> samples)
    {
        _samples.Clear();
        _samples.AddRange(samples);
        Draw();
    }

    public void Clear()
    {
        _samples.Clear();
        Draw();
    }

    private void Draw()
    {
        var x = _samples.Select(s => s.Time.LocalDateTime.ToOADate()).ToArray();
        if (_samples.Any(s => s.MeterKw is not null))
        {
            DrawPlot(PowerPlot, "电池功率和并网点功率 (kW)", x, 5,
                ("并网点", Orange, s => s.MeterKw ?? double.NaN), ("电池", Blue, s => s.BatteryPowerKw));
        }
        else
        {
            DrawPlot(PowerPlot, "电池功率 (kW)，放电为正", x, 5, ("", Blue, s => s.BatteryPowerKw));
        }

        DrawPlot(SocPlot, "SOC (%)", x, 1, ("", Green, s => s.Soc));
        DrawPlot(CellPlot, "单体电压 (mV)", x, 10, ("最高", Red, s => s.MaxCellMv), ("最低", Cyan, s => s.MinCellMv));
        DrawPlot(TemperaturePlot, "电池温度 (°C)", x, 2, ("最高", Red, s => s.MaxTemperature), ("最低", Cyan, s => s.MinTemperature));
    }

    private void DrawPlot(WpfPlot control, string title, double[] x, double minimumSpan,
        params (string Name, Color Color, Func<EssSample, double> Value)[] series)
    {
        var plot = control.Plot;
        plot.Clear();
        double low = double.MaxValue, high = double.MinValue;
        foreach (var (name, color, value) in series)
        {
            // 电表离线的时刻没有数据（NaN），画图时跳过。
            var points = _samples.Select((s, i) => (X: x[i], Y: value(s))).Where(p => !double.IsNaN(p.Y)).ToArray();
            if (points.Length == 0)
            {
                continue;
            }

            var (lineX, y) = (points.Select(p => p.X).ToArray(), points.Select(p => p.Y).ToArray());

            (low, high) = (Math.Min(low, y.Min()), Math.Max(high, y.Max()));
            var line = plot.Add.ScatterLine(lineX, y, color);
            line.LineWidth = 1.8f;

            if (name.Length > 0)
            {
                // 在曲线末端直接标注，"最高"在线上方、"最低"在线下方，两条线靠得很近时也不会重叠。
                var label = plot.Add.Text(name, lineX[^1], y[^1]);
                label.LabelFontColor = color;
                label.LabelFontSize = 12;
                label.LabelAlignment = name is "最高" or "并网点" ? Alignment.LowerLeft : Alignment.UpperLeft;
            }
        }

        plot.Title(title, 13);
        plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.DateTimeAutomatic
        {
            LabelFormatter = _samples.Count > 0 && _samples[^1].Time - _samples[0].Time > TimeSpan.FromHours(12)
                ? t => t.ToString("MM-dd HH:mm")
                : t => t.ToString("HH:mm:ss"),
        };
        plot.Font.Set(ChartFont.Name);

        if (x.Length > 0)
        {
            // 数据几乎不变时也保留最小量程，避免把噪声放大成剧烈波动。
            var padding = Math.Max((minimumSpan - (high - low)) / 2, (high - low) * 0.12);
            var span = Math.Max(x[^1] - x[0], 1.0 / 1440); // 至少显示 1 分钟
            var right = x[0] + span * 1.08; // 右侧留出标注的位置
            plot.Axes.SetLimits(x[0], right, low - padding, high + padding + (series.Length > 1 ? (high - low + 2 * padding) * 0.12 : 0)); // 上方给“最高”标注留位置
        }

        control.Refresh();
    }
}
