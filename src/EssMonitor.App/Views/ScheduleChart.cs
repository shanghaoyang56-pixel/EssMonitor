using EssMonitor.Infrastructure.Control;
using ScottPlot;
using ScottPlot.WPF;

namespace EssMonitor.App.Views;

/// <summary>全天充放电计划图：横轴 0–24 点，向上为放电，向下为充电。</summary>
public sealed class ScheduleChart : WpfPlot
{
    public void Show(PowerSchedule schedule)
    {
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

        Plot.Add.HorizontalLine(0, 1, Colors.Gray);
        Plot.Title("全天计划 (kW)，向上放电，向下充电", 13);
        Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(
            Enumerable.Range(0, 13).Select(i => i * 2.0).ToArray(),
            Enumerable.Range(0, 13).Select(i => $"{i * 2}:00").ToArray());
        Plot.Font.Set(Fonts.Detect("计划"));
        Plot.Axes.SetLimits(0, 24, -110, 110);
        Refresh();
    }

    private void AddBlock(double start, double end, double kw)
    {
        if (kw == 0 || end <= start)
        {
            return;
        }

        var color = Color.FromHex(kw > 0 ? "#1D6FD8" : "#1E9E5A");
        var block = Plot.Add.Rectangle(start, end, Math.Min(0, kw), Math.Max(0, kw));
        block.FillColor = color.WithAlpha(0.55);
        block.LineColor = color;
    }
}
