using System.Globalization;

namespace EssMonitor.App.ViewModels;

/// <summary>时刻的文本格式：08:30，一天结束写 24:00。</summary>
internal static class TimeText
{
    public static string Format(TimeSpan t) => t == TimeSpan.FromDays(1) ? "24:00" : t.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    public static bool TryParse(string text, out TimeSpan time)
    {
        text = text.Trim();
        if (text == "24:00")
        {
            time = TimeSpan.FromDays(1);
            return true;
        }

        return TimeSpan.TryParseExact(text, [@"hh\:mm", @"h\:mm"], CultureInfo.InvariantCulture, out time);
    }
}
