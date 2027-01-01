using EssMonitor.App.Services;
using ScottPlot;

namespace EssMonitor.App.Views;

/// <summary>图表的统一外观，颜色跟随主题。</summary>
public static class ChartStyle
{
    public static Color Blue => Get("PrimaryBrush");
    public static Color Green => Get("GoodBrush");
    public static Color Red => Get("BadBrush");
    public static Color Orange => Get("OrangeBrush");
    public static Color Cyan => Get("CyanBrush");
    public static Color Muted => Get("MutedBrush");

    public static Color Get(string key) => Theme.Color(key) is var c ? new Color(c.R, c.G, c.B, c.A) : default;

    /// <summary>每次画完内容后调用：去掉边框，只留浅色横线，坐标文字用次要颜色。</summary>
    public static void Apply(Plot plot, string? title = null)
    {
        plot.FigureBackground.Color = Get("CardBrush");
        plot.DataBackground.Color = Get("CardBrush");
        plot.Axes.Color(Muted);
        foreach (var (axis, space) in new (IAxis, float)[] { (plot.Axes.Top, 10), (plot.Axes.Right, 28) })
        {
            axis.FrameLineStyle.Width = 0;
            axis.MajorTickStyle.Length = 0;
            axis.MinorTickStyle.Length = 0;
            axis.MinimumSize = space; // 留一点空，否则边上的刻度文字会被截掉一半
        }

        plot.Axes.Left.FrameLineStyle.Width = 0;
        plot.Axes.Left.MajorTickStyle.Length = 0;
        plot.Axes.Left.MinorTickStyle.Length = 0;
        plot.Axes.Bottom.FrameLineStyle.Color = Get("LineBrush");
        plot.Axes.Bottom.MajorTickStyle.Length = 0;
        plot.Axes.Bottom.MinorTickStyle.Length = 0;
        plot.Grid.XAxisStyle.IsVisible = false;
        plot.Grid.MajorLineColor = Get("LineBrush");
        plot.Legend.BackgroundColor = Get("CardBrush");
        plot.Legend.OutlineColor = Get("LineBrush");
        plot.Legend.FontColor = Get("TextBrush");
        plot.Legend.ShadowColor = Colors.Transparent;
        if (title is not null)
        {
            plot.Title(title, 13);
            plot.Axes.Title.Label.ForeColor = Get("TextBrush");
        }

        plot.Font.Set(ChartFont.Name);
        plot.Legend.FontName = ChartFont.Name;
    }
}
