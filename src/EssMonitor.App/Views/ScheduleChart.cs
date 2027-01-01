using EssMonitor.App.Services;
using EssMonitor.Infrastructure.Control;
using ScottPlot;
using ScottPlot.WPF;

namespace EssMonitor.App.Views;

/// <summary>全天充放电计划图：横轴 0–24 点，向上为放电，向下为充电。</summary>
public sealed class ScheduleChart : WpfPlot
{
    private Action? _redraw;

    public ScheduleChart() => Theme.Changed += () => _redraw?.Invoke();

    public void Show(PowerSchedule schedule)
    {
        _redraw = () => Show(schedule); // 换主题时用同样的数据重画
        Plot.Clear();
        foreach (var s in schedule.Segments)
        {
            if (s.End > s.Start)
            {
                AddBlock(s.Start.TotalHours, s.End.TotalHours, s.PowerKw);
            }
            else
            {
                AddBlock(s.Start.TotalHours, 24, s.PowerKw);
                AddBlock(0, s.End.TotalHours, s.PowerKw);
            }
        }

        Plot.Add.HorizontalLine(0, 1, ChartStyle.Muted);
        Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(
            Enumerable.Range(0, 13).Select(i => i * 2.0).ToArray(),
            Enumerable.Range(0, 13).Select(i => $"{i * 2}:00").ToArray());
        ChartStyle.Apply(Plot, "全天计划 (kW)，向上放电，向下充电");
        Plot.Axes.SetLimits(0, 24, -115, 115);
        Refresh();
    }

    private void AddBlock(double start, double end, double kw)
    {
        if (kw == 0 || end <= start)
        {
            return;
        }

        var color = kw > 0 ? ChartStyle.Blue : ChartStyle.Green;
        var block = Plot.Add.Rectangle(start, end, Math.Min(0, kw), Math.Max(0, kw));
        block.FillColor = color.WithAlpha(0.55);
        block.LineColor = color;
    }
}
