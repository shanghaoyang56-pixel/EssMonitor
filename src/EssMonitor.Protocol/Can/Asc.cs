using System.Globalization;

namespace EssMonitor.Protocol.Can;

/// <summary>
/// Vector ASC 文本格式：CANoe、CANalyzer、BUSMASTER、python-can 都能直接打开，便于把现场报文发给 BMS 厂家分析。
/// </summary>
public static class Asc
{
    public static string Header(DateTimeOffset startedAt)
    {
        var date = startedAt.LocalDateTime.ToString("ddd MMM dd HH:mm:ss.fff yyyy", CultureInfo.InvariantCulture);
        return $"date {date}\nbase hex  timestamps absolute\ninternal events logged\nBegin Triggerblock {date}\n   0.000000 Start of measurement\n";
    }

    public static string Line(TimeSpan elapsed, CanFrame frame, bool transmitted) => string.Create(CultureInfo.InvariantCulture,
        $"{elapsed.TotalSeconds,11:0.000000} 1  {frame.Id:X}{(frame.IsExtended ? "x" : ""),-8} {(transmitted ? "Tx" : "Rx")}   d {frame.Data.Length} {string.Join(' ', frame.Data.Select(b => b.ToString("X2")))}\n");

    public const string Footer = "End TriggerBlock\n";
}
