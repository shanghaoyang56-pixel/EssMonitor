using System.Windows.Media;

namespace EssMonitor.App.Views;

/// <summary>图表字体。自动检测可能选中繁体字体（标点居中、字形不同），所以优先用微软雅黑。</summary>
public static class ChartFont
{
    private const string Preferred = "Microsoft YaHei";

    public static string Name { get; } =
        Fonts.SystemFontFamilies.Any(f => f.Source == Preferred || f.FamilyNames.Values.Contains(Preferred))
            ? Preferred
            : ScottPlot.Fonts.Detect("电池");
}
