using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using EssMonitor.App.Services;
using EssMonitor.Core;
using EssMonitor.Core.Models;

namespace EssMonitor.App.ViewModels;

/// <summary>电芯热力图里的一格。</summary>
public sealed partial class CellItem(int index) : ObservableObject
{
    public string Number { get; } = (index % PackLayout.CellsPerPack + 1).ToString();

    [ObservableProperty]
    private string _voltage = "—";

    [ObservableProperty]
    private Brush? _background;

    [ObservableProperty]
    private string _toolTip = PackLayout.DescribeCell(index);
}

public sealed partial class PackItem(int index) : ObservableObject
{
    public string Name { get; } = $"{index + 1}# 电池包";

    public IReadOnlyList<CellItem> Cells { get; } =
        Enumerable.Range(index * PackLayout.CellsPerPack, PackLayout.CellsPerPack).Select(i => new CellItem(i)).ToList();

    [ObservableProperty]
    private string _summary = "—";
}

/// <summary>
/// 240 节电芯热力图：按相对平均值的偏差着色，偏低为蓝、正常为绿、偏高为橙红。
/// 用偏差而不是绝对电压，是因为磷酸铁锂的电压平台很平，一致性问题只有看偏差才明显。
/// </summary>
public sealed partial class CellsViewModel : ObservableObject
{
    private const double FullScaleMv = 60;
    private Brush[] _palette = CreatePalette();
    private BmsSnapshot? _last;

    public CellsViewModel() => Theme.Changed += () =>
    {
        _palette = CreatePalette();
        if (_last is not null)
        {
            Update(_last);
        }
    };

    public IReadOnlyList<PackItem> Packs { get; } = Enumerable.Range(0, PackLayout.PackCount).Select(i => new PackItem(i)).ToList();

    [ObservableProperty]
    private string _summary = "等待数据";

    public void Update(BmsSnapshot bms)
    {
        var cells = bms.CellsMv;
        if (cells.Count != PackLayout.CellCount || cells.Any(c => c == 0))
        {
            return; // 全部电芯帧还没收齐
        }

        _last = bms;

        var average = cells.Average(c => c);
        for (var p = 0; p < Packs.Count; p++)
        {
            var pack = Packs[p];
            var offset = p * PackLayout.CellsPerPack;
            for (var i = 0; i < pack.Cells.Count; i++)
            {
                var mv = cells[offset + i];
                var item = pack.Cells[i];
                item.Voltage = mv.ToString();
                item.Background = _palette[ColorIndex(mv - average)];
                item.ToolTip = $"{PackLayout.DescribeCell(offset + i)}：{mv} mV（偏差 {mv - average:+0;-0;0} mV）";
            }

            var own = cells.Skip(offset).Take(PackLayout.CellsPerPack).ToList();
            var temps = bms.Temperatures.Skip(p * PackLayout.TemperaturesPerPack).Take(PackLayout.TemperaturesPerPack)
                .Where(t => !double.IsNaN(t)).DefaultIfEmpty(double.NaN).ToList();
            pack.Summary = $"{own.Sum(c => c) / 1000.0:0.0} V   压差 {own.Max() - own.Min()} mV   温度 {temps.Min():0}–{temps.Max():0} °C";
        }

        // 极值从这批电芯数据里算，不用 BMS_Extremes 报文：两者不是同一时刻的数据，会和格子颜色对不上。
        var all = cells.ToArray();
        var (max, min) = (all.Max(), all.Min());
        Summary = $"平均 {average:0} mV    最高 {max} mV（{PackLayout.DescribeCell(Array.IndexOf(all, max))}）    " +
                  $"最低 {min} mV（{PackLayout.DescribeCell(Array.IndexOf(all, min))}）    压差 {max - min} mV";
    }

    private int ColorIndex(double deviation)
    {
        var t = Math.Clamp(deviation / FullScaleMv, -1, 1);
        return (int)Math.Round((t + 1) / 2 * (_palette.Length - 1));
    }

    private static Brush[] CreatePalette()
    {
        var low = Theme.Color("CellLowColor");
        var middle = Theme.Color("CellMiddleColor");
        var high = Theme.Color("CellHighColor");
        return Enumerable.Range(0, 41).Select(i =>
        {
            var t = i / 20.0 - 1;
            var brush = new SolidColorBrush(t < 0 ? Mix(middle, low, -t) : Mix(middle, high, t));
            brush.Freeze();
            return (Brush)brush;
        }).ToArray();
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
}
