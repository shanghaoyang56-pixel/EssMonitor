using System.Windows.Controls;
using EssMonitor.App.Services;
using EssMonitor.Core.Models;

namespace EssMonitor.App.Views;

/// <summary>
/// 四张趋势图：功率、SOC、单体电压极值、温度极值。实时页用 Append 滚动显示最近 10 分钟，历史页用 Load 显示整段。
/// 数据每秒才来一次，所以每次直接用当前窗口重画，不需要维护增量曲线。
/// </summary>
public partial class TrendCharts : UserControl
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly List<EssSample> _samples = [];

    public TrendCharts()
    {
        InitializeComponent();
        Theme.Changed += Draw;
        Draw();
    }

    /// <summary>没有数据时显示的提示。</summary>
    public string EmptyMessage
    {
        set
        {
            foreach (var chart in new[] { PowerChart, SocChart, CellChart, TemperatureChart })
            {
                chart.EmptyMessage = value;
            }
        }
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
        PowerChart.Show(_samples, 5,
            new("并网点", "OrangeBrush", "0.0", s => s.MeterKw ?? double.NaN),
            new("电池（放电为正）", "PrimaryBrush", "0.0", s => s.BatteryPowerKw, Baseline: 0));
        SocChart.Show(_samples, 1, new TrendSeries("SOC", "GoodBrush", "0.0", s => s.Soc, Baseline: double.NaN));
        CellChart.Show(_samples, 10,
            new("最高", "BadBrush", "0", s => s.MaxCellMv), new("最低", "CyanBrush", "0", s => s.MinCellMv));
        TemperatureChart.Show(_samples, 2,
            new("最高", "BadBrush", "0", s => s.MaxTemperature), new("最低", "CyanBrush", "0", s => s.MinTemperature));
    }
}
