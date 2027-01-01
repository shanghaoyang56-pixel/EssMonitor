using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace EssMonitor.App.Services;

/// <summary>深色 / 浅色主题：换掉 Themes 下的颜色字典，并让 WPF-UI 的控件跟着换。</summary>
public static class Theme
{
    private static ResourceDictionary? _colors; // 当前的颜色字典；启动时是 App.xaml 里写的那份

    public static bool IsDark { get; private set; } = true;

    /// <summary>颜色换完之后触发；图表等不能用 DynamicResource 的地方据此重画。</summary>
    public static event Action? Changed;

    public static void Apply(bool dark)
    {
        var colors = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml") };
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        dictionaries.Remove(_colors ?? dictionaries.Single(d => d.Source?.OriginalString == "Themes/Dark.xaml"));
        dictionaries.Add(colors);
        (_colors, IsDark) = (colors, dark);

        var theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        ApplicationThemeManager.Apply(theme, WindowBackdropType.None, updateAccent: false);
        // 四档强调色都用同一个蓝：库自己推算的深色版本接近白色，主按钮不醒目。
        var accent = Color("PrimaryBrush");
        ApplicationAccentColorManager.Apply(accent, accent, accent, accent);
        Changed?.Invoke();
    }

    public static Color Color(string key) => Application.Current.Resources[key] switch
    {
        SolidColorBrush brush => brush.Color,
        Color color => color,
        _ => throw new ArgumentException($"主题里没有颜色 {key}"),
    };
}
