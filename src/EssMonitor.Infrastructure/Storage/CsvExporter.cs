using System.Globalization;
using System.Text;
using EssMonitor.Core.Models;

namespace EssMonitor.Infrastructure.Storage;

/// <summary>导出运行数据为 CSV：UTF-8 带 BOM（Excel 直接打开不乱码），数值固定用小数点。</summary>
public static class CsvExporter
{
    public const string Header = "时间,总压(V),电流(A),SOC(%),电池功率(kW),电网功率(kW),最高单体(mV),最低单体(mV),最高温度(°C),最低温度(°C),状态";

    public static async Task ExportAsync(IEnumerable<EssSample> samples, string path)
    {
        await using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await writer.WriteLineAsync(Header);
        foreach (var s in samples)
        {
            await writer.WriteLineAsync(Format(s));
        }
    }

    public static string Format(EssSample s) => string.Create(CultureInfo.InvariantCulture,
        $"{s.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss},{s.Voltage:0.0},{s.Current:0.0},{s.Soc:0.0},{s.BatteryPowerKw:0.0},{s.GridPowerKw:0.0},{s.MaxCellMv},{s.MinCellMv},{s.MaxTemperature:0},{s.MinTemperature:0},{s.State}");
}
