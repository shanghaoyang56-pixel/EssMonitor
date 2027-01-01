using EssMonitor.Core.Models;
using EssMonitor.Protocol.Modbus;

namespace EssMonitor.Protocol.Pcs;

/// <summary>
/// PCS 的寄存器表。内置的见 pcs.json，说明见 docs/protocol.md；换 PCS 时提供外部 JSON 文件。
/// </summary>
public sealed record PcsRegisterMap : RegisterMap
{
    public const byte UnitId = 1;

    /// <summary>内置寄存器表里看门狗停机的故障码。</summary>
    public const ushort WatchdogFaultCode = 0x90;

    public const string RunCommand = "RunCommand";
    public const string PowerSetpoint = "PowerSetpoint";
    public const string FaultReset = "FaultReset";

    /// <summary>上位机心跳：每次写一个和上次不同的值，间隔为看门狗时限的 1/4，最长 1 秒。</summary>
    public const string Heartbeat = "Heartbeat";

    /// <summary>
    /// 看门狗时限（秒），0 为关闭。运行中超过时限没有收到新的心跳，PCS 自行停机，
    /// 防止上位机崩溃或网线断开后设备按最后一次的功率一直运行。
    /// </summary>
    public const string WatchdogTimeout = "WatchdogTimeout";

    private static readonly string[] Required = ["RunState", "ActivePower", RunCommand, PowerSetpoint];
    private static readonly string[] Measurements =
        ["RunState", "ActivePower", "ReactivePower", "GridVoltage", "GridFrequency", "DcVoltage", "DcCurrent", "IgbtTemperature", "ChargedEnergy", "DischargedEnergy", "FaultCode"];
    private static readonly string[] Controls = [RunCommand, PowerSetpoint, FaultReset, Heartbeat, WatchdogTimeout];

    public static PcsRegisterMap BuiltIn { get; } = LoadEmbedded<PcsRegisterMap>("pcs.json");

    /// <summary>写单个寄存器用的功能码：6 或 16。32 位的点总是用 16。</summary>
    public int WriteFunction { get; init; } = 6;

    /// <summary>运行状态的原始值 → 含义。多个原始值可以对应同一种状态；没列出的值当作数据不可信。</summary>
    public required IReadOnlyDictionary<long, PcsRunState> RunStates { get; init; }

    public int StartValue { get; init; } = 1;
    public int StopValue { get; init; }
    public int ResetValue { get; init; } = 1;

    /// <summary>因收不到心跳而停机时的故障码；设备不区分就不填。</summary>
    public uint? WatchdogTripCode { get; init; }

    /// <summary>有心跳寄存器，上位机消失后 PCS 才会自行停机。时限固定、不能设置的设备可以没有 WatchdogTimeout。</summary>
    public bool HasWatchdog => Points.ContainsKey(Heartbeat);

    public IReadOnlyList<RegisterBlock> MeasurementBlocks => BlocksFor(Measurements);

    /// <summary>控制区只回读功率设定（重启接管要用）和看门狗时限，总是用功能码 3。</summary>
    public IReadOnlyList<RegisterBlock> ControlBlocks => BlocksFor([PowerSetpoint, WatchdogTimeout]);

    public static PcsRegisterMap Load(string path) => Load<PcsRegisterMap>(path);

    public static PcsRegisterMap Parse(string json) => Parse<PcsRegisterMap>(json);

    public override string? Validate()
    {
        if (ValidatePoints(Required, [.. Measurements, .. Controls], ["ActivePower", PowerSetpoint]) is { } problem)
        {
            return problem;
        }

        // 控制点地址重叠多半是抄错了，写下去会动到别的功能，必须拦住。
        var controls = Controls.Where(Points.ContainsKey).ToList();
        foreach (var a in controls)
        {
            foreach (var b in controls.Where(b => string.CompareOrdinal(a, b) < 0))
            {
                var (p, q) = (Points[a], Points[b]);
                if (p.Address < q.Address + q.Length && q.Address < p.Address + p.Length)
                {
                    return $"控制点地址重叠：{a} 和 {b}";
                }
            }
        }

        return RunStates is null ? "寄存器表缺少 runStates"
            : Points["RunState"] is { Type: RegisterType.Float32 } or { Scale: not 1 } ? "RunState 必须是整数，scale 为 1"
            : Points.ContainsKey(WatchdogTimeout) && !Points.ContainsKey(Heartbeat) ? "有 WatchdogTimeout 就必须有 Heartbeat，否则 PCS 会一直误停机"
            : Points.ContainsKey(WatchdogTimeout) && !CanWrite(WatchdogTimeout, 1) ? "WatchdogTimeout 至少要能表示 1 秒，请检查 scale"
            : WriteFunction is not (6 or 16) ? "writeFunction 应为 6 或 16"
            : Enum.GetValues<PcsRunState>().Where(s => !RunStates.Values.Contains(s)).Select(s => s.ToString()).ToArray() is { Length: > 0 } states
                ? $"runStates 没有对应 {string.Join("、", states)} 的值"
            : StartValue == StopValue ? "startValue 和 stopValue 不能相同"
            : !CanWrite(RunCommand, StartValue) || !CanWrite(RunCommand, StopValue) ? "startValue 或 stopValue 超出 RunCommand 能表示的范围"
            : Points.ContainsKey(FaultReset) && (ResetValue == 0 || !CanWrite(FaultReset, ResetValue)) ? "resetValue 不能为 0，也不能超出 FaultReset 能表示的范围"
            : null;
    }

    /// <exception cref="InvalidDataException">运行状态是寄存器表里没有的值。</exception>
    public PcsSnapshot Decode(IReadOnlyDictionary<int, ushort> measurements, IReadOnlyDictionary<int, ushort> control, DateTimeOffset time)
    {
        var state = (long)Points["RunState"].Decode(measurements);
        var fault = (uint)Math.Clamp(Value("FaultCode", measurements, 0), 0, uint.MaxValue);
        return new PcsSnapshot
        {
            Time = time,
            RunState = RunStates.TryGetValue(state, out var run) ? run : throw new InvalidDataException($"运行状态值 {state} 不在寄存器表的 runStates 里"),
            ActivePowerKw = Finite("ActivePower", measurements),
            ReactivePowerKvar = Value("ReactivePower", measurements, double.NaN),
            GridVoltage = Value("GridVoltage", measurements, double.NaN),
            GridFrequency = Value("GridFrequency", measurements, double.NaN),
            DcVoltage = Value("DcVoltage", measurements, double.NaN),
            DcCurrent = Value("DcCurrent", measurements, double.NaN),
            IgbtTemperature = Value("IgbtTemperature", measurements, double.NaN),
            ChargedKwh = Energy("ChargedEnergy", measurements), // 0 表示没有表底，报表会跳过
            DischargedKwh = Energy("DischargedEnergy", measurements),
            FaultCode = fault,
            WatchdogTripped = WatchdogTripCode is { } code && fault == code,
            PowerSetpointKw = Finite(PowerSetpoint, control),
        };
    }

    /// <summary>模拟器用：把快照编码成 (地址, 寄存器值)。</summary>
    public IEnumerable<(ushort Address, ushort[] Values)> EncodeMeasurements(PcsSnapshot s)
    {
        var fault = s.FaultCode == WatchdogFaultCode ? WatchdogTripCode ?? WatchdogFaultCode : s.FaultCode;
        (string Name, double Value)[] values =
        [
            ("RunState", RunStates.First(r => r.Value == s.RunState).Key), ("ActivePower", s.ActivePowerKw), ("ReactivePower", s.ReactivePowerKvar),
            ("GridVoltage", s.GridVoltage), ("GridFrequency", s.GridFrequency), ("DcVoltage", s.DcVoltage), ("DcCurrent", s.DcCurrent),
            ("IgbtTemperature", s.IgbtTemperature), ("ChargedEnergy", s.ChargedKwh), ("DischargedEnergy", s.DischargedKwh), ("FaultCode", fault),
        ];
        return values.Where(v => Points.ContainsKey(v.Name)).Select(v => (Points[v.Name].Address, Points[v.Name].Encode(v.Value)));
    }

    /// <summary>心跳计数，按寄存器类型取低 15 位，任何类型都放得下。</summary>
    public ushort[] EncodeHeartbeat(int beat) => Points[Heartbeat].Encode((beat & 0x7FFF) * Points[Heartbeat].Scale);

    private double Finite(string name, IReadOnlyDictionary<int, ushort> registers) =>
        Points[name].Decode(registers) is var v && double.IsFinite(v) ? v : throw new InvalidDataException($"{name} 不是有效数字");

    private double Energy(string name, IReadOnlyDictionary<int, ushort> registers) =>
        Value(name, registers, 0) is var v && double.IsFinite(v) ? v : 0; // NaN 存不进数据库

    private bool CanWrite(string name, int value)
    {
        var p = Points[name];
        var written = p.Encode(value);
        var registers = written.Select((w, i) => (Key: p.Address + i, w)).ToDictionary(x => x.Key, x => x.w);
        return Math.Abs(p.Decode(registers) - value) < 1e-6;
    }
}
