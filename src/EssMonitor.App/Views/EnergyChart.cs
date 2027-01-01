using EssMonitor.App.Services;
using EssMonitor.Infrastructure.Analysis;
using ScottPlot;
using ScottPlot.WPF;

namespace EssMonitor.App.Views;

/// <summary>每日充放电量柱状图，充电和放电并排。</summary>
public sealed class EnergyChart : WpfPlot
{
    private Action _redraw;

    public EnergyChart()
    {
        _redraw = () => ChartStyle.Apply(Plot, "每日充放电量 (kWh)"); // 还没有数据时的空图
        _redraw();
        Theme.Changed += () =>
        {
            _redraw();
            Refresh();
        };
    }

    public void Show(IReadOnlyList<DailyEnergy> days)
    {
        _redraw = () => Show(days); // 换主题时用同样的数据重画
        Plot.Clear();
        Add(days.Select((d, i) => (i - 0.2, d.ChargedKwh)), "充电", ChartStyle.Green);
        Add(days.Select((d, i) => (i + 0.2, d.DischargedKwh)), "放电", ChartStyle.Blue);

        // 天数多时隔几天标一个日期，避免文字重叠。
        var step = Math.Max(1, (int)Math.Ceiling(days.Count / 15.0));
        var ticks = Enumerable.Range(0, days.Count).Where(i => i % step == 0).ToArray();
        Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(
            ticks.Select(i => (double)i).ToArray(), ticks.Select(i => days[i].Date.ToString("MM-dd")).ToArray());

        var max = days.Count == 0 ? 100 : Math.Max(10, days.Max(d => Math.Max(d.ChargedKwh, d.DischargedKwh)));
        Plot.Axes.SetLimits(-0.6, Math.Max(days.Count, 1) - 0.4, 0, max * 1.2);
        ChartStyle.Apply(Plot, "每日充放电量 (kWh)");
        Plot.ShowLegend(Alignment.UpperRight);
        Refresh();
    }

    private void Add(IEnumerable<(double Position, double Value)> values, string name, Color color)
    {
        var bars = Plot.Add.Bars(values.Select(v => new Bar
        {
            Position = v.Position, Value = v.Value, Size = 0.36, FillColor = color, LineWidth = 0,
        }).ToArray());
        bars.LegendText = name;
    }
}
