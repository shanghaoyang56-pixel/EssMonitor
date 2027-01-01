using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Analysis;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Infrastructure.Cloud;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Meter;
using EssMonitor.Infrastructure.Modbus;
using EssMonitor.Infrastructure.Pcs;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Meter;
using EssMonitor.Protocol.Pcs;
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

    /// <summary>PCS 走 RS485 串口（Modbus RTU），不走网口。</summary>
    public bool PcsUseSerial { get; init; }

    public SerialLine PcsSerial { get; init; } = new();

    /// <summary>外部 DBC 文件，空表示用内置的。</summary>
    public string DbcFile { get; init; } = "";

    /// <summary>外部 PCS 寄存器表（JSON），空表示用内置的。</summary>
    public string PcsMapFile { get; init; } = "";

    /// <summary>PCS 多少秒收不到上位机心跳就自行停机，0 为关闭。</summary>
    public int WatchdogSeconds { get; init; } = 10;

    /// <summary>运行数据和单体电压的保留天数，0 为永久。告警和操作记录不清理。</summary>
    public int RetentionDays { get; init; } = 180;

    public double MinSoc { get; init; } = 10;
    public double MaxSoc { get; init; } = 95;
    public GridOptions Grid { get; init; } = new();
    public MqttOptions Mqtt { get; init; } = new();
    public AlarmThresholds Thresholds { get; init; } = new();
    /// <summary>界面用深色还是浅色主题。</summary>
    public bool DarkTheme { get; init; } = true;

    public IReadOnlyList<TariffSegment> Tariff { get; init; } = TariffPlan.Default.Segments;
    public IReadOnlyList<ScheduleSegment> Schedule { get; init; } = PowerSchedule.Default.Segments;

    /// <summary>检查各项设置；没有问题返回 null。保存和连接前都要通过，否则一个写错的阈值就可能让保护失效。</summary>
    public string? Validate()
    {
        var t = Thresholds;
        double[] numbers =
        [
            t.CellHighWarningMv, t.CellHighCriticalMv, t.CellLowWarningMv, t.CellLowCriticalMv, t.CellSpreadWarningMv, t.CellSpreadCriticalMv,
            t.TemperatureHighWarning, t.TemperatureHighCritical, t.TemperatureLowWarning, t.TemperatureSpreadWarning,
            t.SocLowWarning, t.InsulationWarningKohm, t.InsulationCriticalKohm, t.CurrentCritical, MinSoc, MaxSoc,
        ];
        return !numbers.All(double.IsFinite) ? "告警阈值和 SOC 范围必须是有效数字" // NaN 和任何数比较都是 false，对应的保护永远不会触发
            : CanPort is < 1 or > 65535 || PcsPort is < 1 or > 65535 ? "CAN 或 PCS 端口应在 1–65535 之间"
            : WatchdogSeconds is < 0 or > 600 ? "看门狗时限应在 0–600 秒之间"
            : Mqtt.StationId.Length == 0 || Mqtt.StationId.IndexOfAny(['/', '+', '#', ' ']) >= 0 ? "MQTT 站号不能为空，也不能包含 / + # 和空格"
            : Mqtt.Port is < 1 or > 65535 || Mqtt.IntervalSeconds < 1 ? "MQTT 端口或上报间隔不正确"
            : RetentionDays < 0 ? "保留天数不能为负"
            : MinSoc is < 0 or > 100 || MaxSoc is < 0 or > 100 || MinSoc + 5 > MaxSoc ? "SOC 上限至少要比下限高 5%，且都在 0–100 之间"
            : t.CellHighWarningMv > t.CellHighCriticalMv || t.CellSpreadWarningMv > t.CellSpreadCriticalMv ||
              t.TemperatureHighWarning > t.TemperatureHighCritical ? "过压、压差、高温的一级阈值不能高于二级"
            : t.CellLowWarningMv < t.CellLowCriticalMv || t.InsulationWarningKohm < t.InsulationCriticalKohm ? "欠压、绝缘的一级阈值不能低于二级"
            : Grid.Validate() ?? ValidateSerial();
    }

    /// <summary>检查 RS485：参数、从站地址，以及同一个串口有没有被冲突地使用。</summary>
    private string? ValidateSerial()
    {
        var meterSerial = Grid is { Enabled: true, MeterUseSerial: true };
        var problem = (PcsUseSerial ? PcsSerial.Validate("PCS ") : null) ?? (meterSerial ? Grid.MeterSerial.Validate("电表") : null);
        if (problem is not null)
        {
            return problem;
        }

        // 0 是广播地址，设备执行但不应答；248 以上保留。
        if ((PcsUseSerial && PcsUnitId is 0 or > 247) || (meterSerial && Grid.MeterUnitId is 0 or > 247))
        {
            return "走串口时，从站地址应在 1–247 之间";
        }

        if (UseSerialCan && ((PcsUseSerial && SamePort(SerialPort, PcsSerial.Port)) || (meterSerial && SamePort(SerialPort, Grid.MeterSerial.Port))))
        {
            return $"{SerialPort} 已用于 CAN，PCS 和电表要用另外的串口";
        }

        if (!PcsUseSerial || !meterSerial || !SamePort(PcsSerial.Port, Grid.MeterSerial.Port))
        {
            return null;
        }

        return PcsSerial with { Port = "" } != Grid.MeterSerial with { Port = "" } ? "PCS 和电表用同一个串口时，波特率、校验位、停止位必须相同"
            : PcsUnitId == Grid.MeterUnitId ? "PCS 和电表用同一个串口时，从站地址不能相同"
            : null;
    }

    private static bool SamePort(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <exception cref="FormatException">DBC 或寄存器表读不了或内容不对。</exception>
    public EssStation CreateStation(ILoggerFactory loggers, out ICanBus bus)
    {
        var dbc = LoadFile("DBC 文件", DbcFile, BmsProtocol.LoadExternal);
        var pcsMap = LoadFile("PCS 寄存器表", PcsMapFile, PcsRegisterMap.Load);
        var meterMap = Grid.Enabled ? LoadFile("电表寄存器表", Grid.MeterMapFile, MeterRegisterMap.Load) : null;
        var canLogger = loggers.CreateLogger("CAN");
        bus = UseSerialCan ? SlcanBus.OverSerial(SerialPort, BaudRate, canLogger) : SlcanBus.OverTcp(CanHost, CanPort, canLogger);
        var pcsLink = PcsUseSerial ? RtuModbusLink.OverSerial(PcsSerial) : (ModbusLink)new TcpModbusLink(PcsHost, PcsPort);
        var meterLink = !Grid.MeterUseSerial ? new TcpModbusLink(Grid.MeterHost, Grid.MeterPort)
            : PcsUseSerial && SamePort(PcsSerial.Port, Grid.MeterSerial.Port) ? pcsLink // 同一条总线，轮流收发
            : RtuModbusLink.OverSerial(Grid.MeterSerial);
        var pcs = new PcsClient(pcsLink, PcsUnitId, loggers.CreateLogger("PCS"), map: pcsMap);
        var meter = Grid.Enabled ? new MeterClient(meterLink, Grid.MeterUnitId, loggers.CreateLogger("Meter"), map: meterMap) : null;
        var station = new EssStation(bus, pcs, new AlarmEngine(Thresholds), loggers.CreateLogger("Station"), dbc: dbc, meter: meter)
        {
            Watchdog = TimeSpan.FromSeconds(WatchdogSeconds),
            Schedule = new PowerSchedule(Schedule),
        };
        station.Grid.Options = Grid;
        (station.Limiter.MinSoc, station.Limiter.MaxSoc) = (MinSoc, MaxSoc);
        return station;
    }

    private static T? LoadFile<T>(string what, string path, Func<string, T> load) where T : class
    {
        try
        {
            return path.Length > 0 ? load(path) : null;
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            throw new FormatException($"{what}不可用：{ex.Message}", ex);
        }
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
