using SkiaSharp;

namespace EssMonitor.App.Views;

/// <summary>
/// 图表字体。自动检测可能选中繁体字体（标点居中、字形不同），所以优先用微软雅黑。
/// 图表库按系统登记的字体族名找字体：英文系统登记的是英文名，中文系统登记的是中文名，所以两个名字都要试。
/// </summary>
public static class ChartFont
{
    private static readonly string[] Preferred = ["Microsoft YaHei", "微软雅黑"];

    public static string Name { get; } = Resolve();

    private static string Resolve()
    {
        // 以 SkiaSharp 报告的字体列表为准，并原样返回列表里的名字。
        // 不能用 WPF 的字体列表判断：它两个名字都有，但图表库不一定认。
        string[] families = SKFontManager.Default.GetFontFamilies();
        foreach (string candidate in Preferred)
        {
            string? match = families.FirstOrDefault(f => string.Equals(f, candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return ScottPlot.Fonts.Detect("电池");
    }
}
