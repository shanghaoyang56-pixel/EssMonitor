using EssMonitor.Core;
using EssMonitor.Core.Models;
using EssMonitor.Protocol.Pcs;

namespace EssMonitor.Infrastructure.Alarms;

/// <summary>告警阈值。每项两级：一级只提示，二级停机。默认值按磷酸铁锂电芯的常见范围设置。</summary>
public sealed record AlarmThresholds
{
    public double CellHighWarningMv { get; init; } = 3600;
    public double CellHighCriticalMv { get; init; } = 3650;
    public double CellLowWarningMv { get; init; } = 2900;
    public double CellLowCriticalMv { get; init; } = 2700;
    public double CellSpreadWarningMv { get; init; } = 120;
    public double CellSpreadCriticalMv { get; init; } = 400;
    public double TemperatureHighWarning { get; init; } = 50;
    public double TemperatureHighCritical { get; init; } = 55;
    public double TemperatureLowWarning { get; init; } = 5;
    public double TemperatureSpreadWarning { get; init; } = 10;
    public double SocLowWarning { get; init; } = 10;
    public double InsulationWarningKohm { get; init; } = 200;

    /// <summary>768 V 系统按每伏 100 Ω 的常见要求约为 77 kΩ，取 80。</summary>
    public double InsulationCriticalKohm { get; init; } = 80;

    public double CurrentCritical { get; init; } = 155;
}

/// <summary>告警判定的输入。Bms / Pcs 为 null 表示当前没有可信数据，数值类规则保持原状态。ShouldRun 表示控制状态为运行中，PCS 理应在运行。BmsMissing 是 BMS 在线但没有按时收到的报文，正常为 null。ExportKw 是向电网倒送的功率，没启用防逆流或没有电表数据时为 null。</summary>
public sealed record AlarmInput(BmsSnapshot? Bms, PcsSnapshot? Pcs, bool BmsOnline, bool PcsOnline, bool ShouldRun = false,
    string? BmsMissing = null, bool MeterOnline = true, double? ExportKw = null);

/// <summary>
/// 告警引擎：每条规则是一个边沿触发的状态机。
/// 越限持续超过延时才触发（滤掉瞬时毛刺），恢复要求回到限值内并超过回差（避免在限值附近反复报）。
/// 纯逻辑、不涉及 IO，便于单元测试。
/// </summary>
public sealed class AlarmEngine
{
    public const string BmsOfflineCode = "BMS_OFFLINE";
    public const string PcsOfflineCode = "PCS_OFFLINE";
    public const string BmsDataCode = "BMS_DATA";
    public const string MeterOfflineCode = "METER_OFFLINE";
    public const string GridExportCode = "GRID_EXPORT";

    private readonly object _lock = new();
    private readonly List<Rule> _rules;
    private AlarmThresholds _thresholds;

    public AlarmEngine(AlarmThresholds? thresholds = null)
    {
        _thresholds = thresholds ?? new AlarmThresholds();
        var delay = TimeSpan.FromSeconds(1);
        var fast = TimeSpan.FromMilliseconds(400);

        _rules =
        [
            High("CELL_OV_1", AlarmLevel.Warning, b => b.MaxCellMv, t => t.CellHighWarningMv, 20, delay, b => $"单体电压偏高：{PackLayout.DescribeCell(b.MaxCellIndex)} {b.MaxCellMv} mV"),
            High("CELL_OV_2", AlarmLevel.Critical, b => b.MaxCellMv, t => t.CellHighCriticalMv, 50, fast, b => $"单体过压：{PackLayout.DescribeCell(b.MaxCellIndex)} {b.MaxCellMv} mV"),
            Low("CELL_UV_1", AlarmLevel.Warning, b => b.MinCellMv, t => t.CellLowWarningMv, 50, delay, b => $"单体电压偏低：{PackLayout.DescribeCell(b.MinCellIndex)} {b.MinCellMv} mV"),
            Low("CELL_UV_2", AlarmLevel.Critical, b => b.MinCellMv, t => t.CellLowCriticalMv, 100, fast, b => $"单体欠压：{PackLayout.DescribeCell(b.MinCellIndex)} {b.MinCellMv} mV"),
            High("CELL_DIFF_1", AlarmLevel.Warning, b => b.CellSpreadMv, t => t.CellSpreadWarningMv, 20, delay, b => $"单体压差偏大：{b.CellSpreadMv} mV，最低 {PackLayout.DescribeCell(b.MinCellIndex)}"),
            High("CELL_DIFF_2", AlarmLevel.Critical, b => b.CellSpreadMv, t => t.CellSpreadCriticalMv, 50, delay, b => $"单体压差过大：{b.CellSpreadMv} mV"),
            High("TEMP_HIGH_1", AlarmLevel.Warning, b => b.MaxTemperature, t => t.TemperatureHighWarning, 3, delay, b => $"电池温度偏高：{b.MaxTemperature:0} °C"),
            High("TEMP_HIGH_2", AlarmLevel.Critical, b => b.MaxTemperature, t => t.TemperatureHighCritical, 5, fast, b => $"电池过温：{b.MaxTemperature:0} °C"),
            Low("TEMP_LOW_1", AlarmLevel.Warning, b => b.MinTemperature, t => t.TemperatureLowWarning, 2, delay, b => $"电池温度偏低：{b.MinTemperature:0} °C"),
            High("TEMP_DIFF_1", AlarmLevel.Warning, b => b.MaxTemperature - b.MinTemperature, t => t.TemperatureSpreadWarning, 2, delay, b => $"电池温差偏大：{b.MaxTemperature - b.MinTemperature:0} °C"),
            Low("SOC_LOW_1", AlarmLevel.Warning, b => b.Soc, t => t.SocLowWarning, 2, delay, b => $"SOC 偏低：{b.Soc:0.0} %"),
            Low("INSULATION_1", AlarmLevel.Warning, b => b.InsulationKohm, t => t.InsulationWarningKohm, 50, delay, b => $"绝缘电阻偏低：{b.InsulationKohm:0} kΩ"),
            Low("INSULATION_2", AlarmLevel.Critical, b => b.InsulationKohm, t => t.InsulationCriticalKohm, 20, fast, b => $"绝缘故障：{b.InsulationKohm:0} kΩ"),
            High("CURRENT_2", AlarmLevel.Critical, b => Math.Abs(b.Current), t => t.CurrentCritical, 10, fast, b => $"过流：{b.Current:0.0} A"),

            new Rule("BMS_FAULT", AlarmLevel.Critical, TimeSpan.Zero,
                (i, _) => i.Bms is { } b ? b.Faults != BmsFaults.None : null,
                (i, _) => i.Bms is { } b && b.Faults == BmsFaults.None,
                i => $"BMS 上报故障：{DescribeFaults(i.Bms!.Faults)}"),
            new Rule("PCS_FAULT", AlarmLevel.Critical, TimeSpan.Zero,
                (i, _) => i.Pcs is { } p ? p.RunState == PcsRunState.Fault : null,
                (i, _) => i.Pcs is { } p && p.RunState != PcsRunState.Fault,
                i => $"PCS 故障，故障码 0x{i.Pcs!.FaultCode:X2}"),
            new Rule("PCS_STOPPED", AlarmLevel.Critical, TimeSpan.FromSeconds(1.5),
                (i, _) => i.Pcs is { } p ? i.ShouldRun && p.RunState == PcsRunState.Stopped : null,
                (i, _) => !i.ShouldRun || i.Pcs is { RunState: PcsRunState.Running },
                i => i.Pcs!.FaultCode == PcsRegisterMap.WatchdogFaultCode ? "PCS 看门狗超时，已自行停机" : "PCS 意外停机"),
            new Rule(BmsOfflineCode, AlarmLevel.Critical, TimeSpan.Zero, (i, _) => !i.BmsOnline, (i, _) => i.BmsOnline, _ => "BMS 通信中断"),
            new Rule(BmsDataCode, AlarmLevel.Critical, TimeSpan.Zero, (i, _) => i.BmsMissing is not null, (i, _) => i.Bms is not null,
                i => $"BMS 数据不完整，收不到 {i.BmsMissing}"),
            new Rule(PcsOfflineCode, AlarmLevel.Critical, TimeSpan.Zero, (i, _) => !i.PcsOnline, (i, _) => i.PcsOnline, _ => "PCS 通信中断"),

            // 电表掉线时功率已经自动限制，倒送由功率限制处理，都不需要停机。负荷骤降时会短暂倒送，持续 5 秒才算异常。
            new Rule(MeterOfflineCode, AlarmLevel.Warning, TimeSpan.Zero, (i, _) => !i.MeterOnline, (i, _) => i.MeterOnline, _ => "并网点电表通信中断，已限制功率"),
            new Rule(GridExportCode, AlarmLevel.Warning, TimeSpan.FromSeconds(5), (i, _) => i.ExportKw is { } kw ? kw > 1 : null,
                (i, _) => i.ExportKw is <= 0, i => $"正在向电网倒送 {i.ExportKw:0.0} kW"),
        ];
    }

    public AlarmThresholds Thresholds
    {
        get { lock (_lock) { return _thresholds; } }
        set { lock (_lock) { _thresholds = value; } }
    }

    public IReadOnlyList<AlarmEvent> Active
    {
        get { lock (_lock) { return _rules.Where(r => r.Active is not null).Select(r => r.Active!).ToList(); } }
    }

    public AlarmEvent? FirstCritical => Active.FirstOrDefault(a => a.Level == AlarmLevel.Critical);

    public IReadOnlyList<AlarmEvent> Evaluate(AlarmInput input, DateTimeOffset now)
    {
        lock (_lock)
        {
            return _rules.Select(r => r.Evaluate(input, _thresholds, now)).OfType<AlarmEvent>().ToList();
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _rules.ForEach(r => r.Reset());
        }
    }

    public static string DescribeFaults(BmsFaults faults)
    {
        var names = new (BmsFaults Flag, string Name)[]
        {
            (BmsFaults.CellOverVoltage, "单体过压"), (BmsFaults.CellUnderVoltage, "单体欠压"),
            (BmsFaults.OverTemperature, "过温"), (BmsFaults.UnderTemperature, "低温"), (BmsFaults.OverCurrent, "过流"),
            (BmsFaults.CellImbalance, "压差过大"), (BmsFaults.InsulationLow, "绝缘低"), (BmsFaults.Internal, "内部故障"),
        };
        return string.Join("、", names.Where(n => faults.HasFlag(n.Flag)).Select(n => n.Name));
    }

    private static Rule High(string code, AlarmLevel level, Func<BmsSnapshot, double> value, Func<AlarmThresholds, double> limit,
        double hysteresis, TimeSpan delay, Func<BmsSnapshot, string> message) => new(code, level, delay,
        (i, t) => i.Bms is { } b ? value(b) > limit(t) : null,
        (i, t) => i.Bms is { } b && value(b) <= limit(t) - hysteresis,
        i => message(i.Bms!));

    private static Rule Low(string code, AlarmLevel level, Func<BmsSnapshot, double> value, Func<AlarmThresholds, double> limit,
        double hysteresis, TimeSpan delay, Func<BmsSnapshot, string> message) => new(code, level, delay,
        (i, t) => i.Bms is { } b ? value(b) < limit(t) : null,
        (i, t) => i.Bms is { } b && value(b) >= limit(t) + hysteresis,
        i => message(i.Bms!));

    private sealed class Rule(
        string code, AlarmLevel level, TimeSpan delay,
        Func<AlarmInput, AlarmThresholds, bool?> violated,
        Func<AlarmInput, AlarmThresholds, bool> recovered,
        Func<AlarmInput, string> message)
    {
        private DateTimeOffset? _since;

        public AlarmEvent? Active { get; private set; }

        public AlarmEvent? Evaluate(AlarmInput input, AlarmThresholds thresholds, DateTimeOffset now)
        {
            if (Active is not null)
            {
                if (!recovered(input, thresholds))
                {
                    return null;
                }

                var ended = Active with { Time = now, Recovered = true };
                Reset();
                return ended;
            }

            switch (violated(input, thresholds))
            {
                case null:
                    return null;
                case false:
                    _since = null;
                    return null;
            }

            if (_since is null || now < _since)
            {
                _since = now; // 系统时钟被回拨时重新计时，否则要等时钟追上来才会告警
            }

            if (now - _since < delay)
            {
                return null;
            }

            Active = new AlarmEvent(now, code, level, message(input));
            return Active;
        }

        public void Reset()
        {
            Active = null;
            _since = null;
        }
    }
}
