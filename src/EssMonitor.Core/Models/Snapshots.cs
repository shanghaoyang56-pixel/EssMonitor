namespace EssMonitor.Core.Models;

public enum BmsState : byte
{
    Standby = 0,
    Charging = 1,
    Discharging = 2,
    Fault = 3,
}

/// <summary>BMS 自己上报的故障位（BMS_Alarm 报文的第 0–7 位）。</summary>
[Flags]
public enum BmsFaults : byte
{
    None = 0,
    CellOverVoltage = 1 << 0,
    CellUnderVoltage = 1 << 1,
    OverTemperature = 1 << 2,
    UnderTemperature = 1 << 3,
    OverCurrent = 1 << 4,
    CellImbalance = 1 << 5,
    InsulationLow = 1 << 6,
    Internal = 1 << 7,
}

/// <summary>
/// BMS 状态快照（不可变）。电流和功率统一约定：放电为正，充电为负。
/// </summary>
public sealed record BmsSnapshot
{
    public DateTimeOffset Time { get; init; }
    public double Voltage { get; init; }
    public double Current { get; init; }
    public double Soc { get; init; }
    public double Soh { get; init; }
    public BmsState State { get; init; }
    public bool ContactorClosed { get; init; }
    public double MaxChargeCurrent { get; init; }
    public double MaxDischargeCurrent { get; init; }
    public int MaxCellMv { get; init; }
    public int MinCellMv { get; init; }

    /// <summary>最高/最低电压电芯的下标，从 0 开始。</summary>
    public int MaxCellIndex { get; init; }
    public int MinCellIndex { get; init; }

    public double MaxTemperature { get; init; }
    public double MinTemperature { get; init; }
    public BmsFaults Faults { get; init; }
    public double InsulationKohm { get; init; }

    /// <summary>240 节电芯电压（mV）；还没收到的为 0。</summary>
    public IReadOnlyList<ushort> CellsMv { get; init; } = [];

    /// <summary>60 个温度点（°C）；还没收到的为 NaN。</summary>
    public IReadOnlyList<double> Temperatures { get; init; } = [];

    /// <summary>总压、限流、极值、告警四类汇总报文都至少收到过一次，数据才可用于控制。</summary>
    public bool IsComplete { get; init; }

    public double PowerKw => Voltage * Current / 1000;

    public int CellSpreadMv => MaxCellMv - MinCellMv;
}

public enum PcsRunState : ushort
{
    Stopped = 0,
    Running = 1,
    Fault = 2,
}

/// <summary>PCS（储能变流器）状态快照。功率放电为正。设备没有提供的测量值为 NaN。</summary>
public sealed record PcsSnapshot
{
    public DateTimeOffset Time { get; init; }
    public PcsRunState RunState { get; init; }
    public double ActivePowerKw { get; init; }
    public double ReactivePowerKvar { get; init; }
    public double GridVoltage { get; init; }
    public double GridFrequency { get; init; }
    public double DcVoltage { get; init; }
    public double DcCurrent { get; init; }
    public double IgbtTemperature { get; init; }
    public double ChargedKwh { get; init; }
    public double DischargedKwh { get; init; }
    public uint FaultCode { get; init; }

    /// <summary>因为收不到上位机心跳而自行停机。</summary>
    public bool WatchdogTripped { get; init; }
    public double PowerSetpointKw { get; init; }
}

/// <summary>并网点电表快照。功率从电网取电为正，向电网倒送为负。</summary>
public sealed record MeterSnapshot
{
    public DateTimeOffset Time { get; init; }
    public double PowerKw { get; init; }
    public double ImportedKwh { get; init; }
    public double ExportedKwh { get; init; }
}

/// <summary>每秒一条的运行记录，用于曲线、存库和导出。GridPowerKw 是 PCS 交流侧功率；MeterKw 是并网点功率，没接电表时为 null。</summary>
public sealed record EssSample(
    DateTimeOffset Time,
    double Voltage,
    double Current,
    double Soc,
    double BatteryPowerKw,
    double GridPowerKw,
    int MaxCellMv,
    int MinCellMv,
    double MaxTemperature,
    double MinTemperature,
    string State,
    double ChargedKwh = 0,
    double DischargedKwh = 0,
    double? MeterKw = null);

/// <summary>某一时刻全部电芯的电压（mV），定期存库，用于追溯单节电芯和分析一致性。</summary>
public sealed record CellSample(DateTimeOffset Time, IReadOnlyList<ushort> CellsMv);
