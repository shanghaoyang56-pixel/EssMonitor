using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Analysis;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Infrastructure.Cloud;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Pcs;
using EssMonitor.Protocol.Bms;
using Microsoft.Extensions.Logging;

namespace EssMonitor.Infrastructure;

/// <summary>可保存的配置：连接参数、SOC 范围、告警阈值、削峰填谷计划。</summary>
public sealed record StationSettings
{
    public bool UseSerialCan { get; init; }
    public string CanHost { get; init; } = "127.0.0.1";
    public int CanPort { get; init; } = 9200;
    public string SerialPort { get; init; } = "COM3";
    public int BaudRate { get; init; } = 115200;
    public string PcsHost { get; init; } = "127.0.0.1";
    public int PcsPort { get; init; } = 5020;
    public byte PcsUnitId { get; init; } = 1;

    /// <summary>外部 DBC 文件，空表示用内置的。</summary>
    public string DbcFile { get; init; } = "";

    /// <summary>PCS 多少秒收不到上位机心跳就自行停机，0 为关闭。</summary>
    public int WatchdogSeconds { get; init; } = 10;

    /// <summary>运行数据和单体电压的保留天数，0 为永久。告警和操作记录不清理。</summary>
    public int RetentionDays { get; init; } = 180;

    public double MinSoc { get; init; } = 10;
    public double MaxSoc { get; init; } = 95;
    public MqttOptions Mqtt { get; init; } = new();
    public AlarmThresholds Thresholds { get; init; } = new();
    public IReadOnlyList<TariffSegment> Tariff { get; init; } = TariffPlan.Default.Segments;
    public IReadOnlyList<ScheduleSegment> Schedule { get; init; } = PowerSchedule.Default.Segments;

    public EssStation CreateStation(ILoggerFactory loggers, out ICanBus bus)
    {
        var dbc = DbcFile.Length > 0 ? BmsProtocol.LoadExternal(DbcFile) : null;
        var canLogger = loggers.CreateLogger("CAN");
        bus = UseSerialCan ? SlcanBus.OverSerial(SerialPort, BaudRate, canLogger) : SlcanBus.OverTcp(CanHost, CanPort, canLogger);
        var pcs = new PcsClient(PcsHost, PcsPort, PcsUnitId, loggers.CreateLogger("PCS"));
        var station = new EssStation(bus, pcs, new AlarmEngine(Thresholds), loggers.CreateLogger("Station"), dbc: dbc)
        {
            Watchdog = TimeSpan.FromSeconds(WatchdogSeconds),
            Schedule = new PowerSchedule(Schedule),
        };
        (station.Limiter.MinSoc, station.Limiter.MaxSoc) = (MinSoc, MaxSoc);
        return station;
    }
}

public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>读取配置；文件不存在或损坏时用默认值，不影响程序启动。</summary>
    public StationSettings Load()
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<StationSettings>(File.ReadAllText(path), Options) ?? new StationSettings()
                : new StationSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new StationSettings();
        }
    }

    /// <summary>先写临时文件再替换，避免写到一半断电留下损坏的配置。</summary>
    public void Save(StationSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
        File.Move(temp, path, overwrite: true);
    }
}
