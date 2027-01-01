using EssMonitor.App.Services;
using EssMonitor.Core;
using EssMonitor.Core.Models;
using ScottPlot;
using ScottPlot.WPF;

namespace EssMonitor.App.Views;

/// <summary>单节电芯的历史电压，叠加全部电芯的平均值作参照，偏差一眼可见。</summary>
public sealed class CellHistoryChart : WpfPlot
{
    private Action _redraw;

    public CellHistoryChart()
    {
        _redraw = () => ChartStyle.Apply(Plot, "单体电压 (mV)"); // 还没有数据时的空图
        _redraw();
        Theme.Changed += () =>
        {
            _redraw();
            Refresh();
        };
    }

    public void Show(IReadOnlyList<CellSample> samples, int cell)
    {
        _redraw = () => Show(samples, cell); // 换主题时用同样的数据重画
        Plot.Clear();
        if (samples.Count > 0)
        {
            var x = samples.Select(s => s.Time.LocalDateTime.ToOADate()).ToArray();
            var average = samples.Select(s => s.CellsMv.Average(c => (double)c)).ToArray();
            var values = samples.Select(s => (double)s.CellsMv[cell]).ToArray();
            Add(x, average, "全部平均", ChartStyle.Muted);
            Add(x, values, PackLayout.DescribeCell(cell), ChartStyle.Orange);

            var low = Math.Min(average.Min(), values.Min());
            var high = Math.Max(average.Max(), values.Max());
            var padding = Math.Max(5, (high - low) * 0.15);
            var span = Math.Max(x[^1] - x[0], 1.0 / 1440);
            Plot.Axes.SetLimits(x[0], x[0] + span * 1.02, low - padding, high + padding);

            Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.DateTimeAutomatic
            {
                LabelFormatter = span > 0.5 ? t => t.ToString("MM-dd HH:mm") : t => t.ToString("HH:mm:ss"),
            };
        }

        ChartStyle.Apply(Plot, $"{PackLayout.DescribeCell(cell)} 电压 (mV)");
        Plot.ShowLegend(Alignment.UpperRight);
        Refresh();
    }

    private void Add(double[] x, double[] y, string name, Color color)
    {
        var line = Plot.Add.ScatterLine(x, y, color);
        line.LineWidth = 1.8f;
        line.LegendText = name;
    }
}
