using EssMonitor.Core;
using EssMonitor.Core.Models;
using EssMonitor.Protocol.Pcs;

namespace EssMonitor.Simulator;

public enum FaultScenario
{
    None,

    /// <summary>2#包第 30 节电芯电压持续升高，直到过压。</summary>
    CellOverVoltage,

    /// <summary>3#包第 35 节电芯电压偏低 180 mV，压差过大。</summary>
    Imbalance,

    /// <summary>4#包一个温度点持续升高。</summary>
    OverTemperature,

    /// <summary>绝缘电阻降到 40 kΩ。</summary>
    Insulation,

    /// <summary>BMS 停发 CAN 报文（连接还在，但没有数据）。</summary>
    BmsSilent,

    /// <summary>BMS 只停发极值和告警报文，状态报文照常：看起来在线，但保护要用的数据不再更新。</summary>
    BmsPartial,

    /// <summary>PCS 报故障并停机。</summary>
    PcsFault,

    /// <summary>厂区负荷突然降到原来的 20%，考验防逆流。不是设备故障。</summary>
    LoadDrop,
}

/// <summary>
/// 储能柜物理模型：240 节磷酸铁锂电芯 + 100 kW PCS。线程安全，由 SimulatorHost 定时推进。
/// 电流、功率放电为正。
/// </summary>
public sealed class BatteryPlant
{
    /// <summary>磷酸铁锂开路电压曲线：SOC(%) → V。中间很平，两端陡，所以不能只靠电压估 SOC。</summary>
    private static readonly (double Soc, double Volt)[] OcvCurve =
    [
        (0, 2.80), (5, 3.10), (10, 3.20), (20, 3.25), (40, 3.29), (60, 3.31),
        (80, 3.33), (90, 3.34), (95, 3.36), (98, 3.42), (100, 3.55),
    ];

    private const double CellResistance = 0.00035;
    private const double AmbientTemperature = 25;
    private const double PowerRampKwPerSecond = 50;
    private bool _watchdogTripped;
    private const double MaxCurrent = 140; // 0.5C

    private const int OverVoltageCell = 1 * PackLayout.CellsPerPack + 29;
    private const int WeakCell = 2 * PackLayout.CellsPerPack + 34;
    private const int HotPoint = 3 * PackLayout.TemperaturesPerPack + 5;

    private readonly object _lock = new();
    private readonly Random _random;
    private readonly double[] _socOffset;
    private readonly double[] _tempOffset;
    private readonly ushort[] _cells = new ushort[PackLayout.CellCount];
    private readonly double[] _temperatures = new double[PackLayout.TemperatureCount];

    private double _soc;
    private double _current;
    private double _bodyTemperature = AmbientTemperature;
    private double _power;
    private double _setpoint;
    private double _charged;
    private double _discharged;
    private double _faultSeconds;
    private double _faultUnderLoadSeconds;
    private bool _pcsRunning;
    private bool _pcsFault;
    private bool _contactor;
    private BmsFaults _faults;

    public BatteryPlant(double initialSoc = 60, int seed = 1)
    {
        _random = new Random(seed);
        _soc = initialSoc;
        _socOffset = Enumerable.Range(0, PackLayout.CellCount).Select(_ => (_random.NextDouble() - 0.5) * 1.5).ToArray();
        _tempOffset = Enumerable.Range(0, PackLayout.TemperatureCount).Select(_ => (_random.NextDouble() - 0.5) * 3).ToArray();
        Step(0, 1);
    }

    public FaultScenario Scenario { get; private set; }

    public void Inject(FaultScenario scenario)
    {
        lock (_lock)
        {
            Scenario = scenario;
            _faultSeconds = 0;
            if (scenario == FaultScenario.PcsFault)
            {
                _pcsFault = true;
                _pcsRunning = false;
            }
        }
    }

    /// <summary>推进 realSeconds 秒；speed 只加速 SOC 和电量累计，不加速功率爬坡，方便演示。</summary>
    public void Step(double realSeconds, double speed)
    {
        lock (_lock)
        {
            _faultSeconds += realSeconds;

            var target = _pcsRunning && _contactor && !_pcsFault ? _setpoint : 0;
            if (!_contactor)
            {
                _power = 0;
            }
            else
            {
                var maxStep = PowerRampKwPerSecond * realSeconds;
                _power += Math.Clamp(target - _power, -maxStep, maxStep);
            }

            var voltage = Math.Max(1, _cells.Sum(c => (double)c) / 1000);
            _current = voltage > 100 ? _power * 1000 / voltage : 0;

            var hours = realSeconds * speed / 3600;
            _soc = Math.Clamp(_soc - _current * hours / PackLayout.CapacityAh * 100, 0, 100);
            if (_power > 0)
            {
                _discharged += _power * hours;
            }
            else
            {
                _charged -= _power * hours;
            }

            // 发热与电流平方成正比，向环境温度散热。
            var heating = _current * _current * 1.2e-6 - (_bodyTemperature - AmbientTemperature) * 1e-3;
            _bodyTemperature = Math.Clamp(_bodyTemperature + heating * Math.Min(realSeconds * speed, 300), 0, 80);

            UpdateCells();
            UpdateTemperatures();
            UpdateFaults(realSeconds);
        }
    }

    public BmsCommandOutcome SetContactor(bool closed)
    {
        lock (_lock)
        {
            if (closed && _faults != BmsFaults.None)
            {
                return BmsCommandOutcome.Rejected; // 有故障时不允许合闸
            }

            _contactor = closed;
            return BmsCommandOutcome.Accepted;
        }
    }

    public BmsCommandOutcome ClearFault()
    {
        lock (_lock)
        {
            Scenario = FaultScenario.None;
            UpdateCells();
            UpdateTemperatures();
            _faults = BmsFaults.None;
            return BmsCommandOutcome.Accepted;
        }
    }

    /// <summary>看门狗超时：停止变流，故障码保留到下次启动。接触器由 BMS 管，不在这里动。</summary>
    public void TripWatchdog()
    {
        lock (_lock)
        {
            _pcsRunning = false;
            _watchdogTripped = true;
        }
    }

    public void SetPcs(bool run)
    {
        lock (_lock)
        {
            _watchdogTripped &= !run;
            _pcsRunning = run && !_pcsFault;
        }
    }

    public void ResetPcsFault()
    {
        lock (_lock)
        {
            _pcsFault = false;
            if (Scenario == FaultScenario.PcsFault)
            {
                Scenario = FaultScenario.None;
            }
        }
    }

    public void SetPower(double kw)
    {
        lock (_lock)
        {
            _setpoint = Math.Clamp(kw, -PackLayout.RatedPowerKw, PackLayout.RatedPowerKw);
        }
    }

    public BmsSnapshot GetBms()
    {
        lock (_lock)
        {
            var maxIndex = Array.IndexOf(_cells, _cells.Max());
            var minIndex = Array.IndexOf(_cells, _cells.Min());
            return new BmsSnapshot
            {
                Voltage = _cells.Sum(c => (double)c) / 1000,
                Current = _current,
                Soc = _soc,
                Soh = 98.5,
                State = _faults != BmsFaults.None ? BmsState.Fault
                    : _current > 1 ? BmsState.Discharging
                    : _current < -1 ? BmsState.Charging
                    : BmsState.Standby,
                ContactorClosed = _contactor,
                // 接近充满 / 放空时线性降低允许电流。
                MaxChargeCurrent = _faults != BmsFaults.None ? 0 : MaxCurrent * Math.Clamp((100 - _soc) / 5, 0, 1),
                MaxDischargeCurrent = _faults != BmsFaults.None ? 0 : MaxCurrent * Math.Clamp(_soc / 5, 0, 1),
                MaxCellMv = _cells[maxIndex],
                MinCellMv = _cells[minIndex],
                MaxCellIndex = maxIndex,
                MinCellIndex = minIndex,
                MaxTemperature = _temperatures.Max(),
                MinTemperature = _temperatures.Min(),
                Faults = _faults,
                InsulationKohm = Scenario == FaultScenario.Insulation ? 40 : 2000,
                CellsMv = (ushort[])_cells.Clone(),
                Temperatures = (double[])_temperatures.Clone(),
                IsComplete = true,
            };
        }
    }

    public PcsSnapshot GetPcs()
    {
        lock (_lock)
        {
            var efficiency = _power >= 0 ? 0.985 : 1 / 0.985;
            return new PcsSnapshot
            {
                RunState = _pcsFault ? PcsRunState.Fault : _pcsRunning ? PcsRunState.Running : PcsRunState.Stopped,
                ActivePowerKw = _power * efficiency,
                GridVoltage = 400 + Noise(1.5),
                GridFrequency = 50 + Noise(0.02),
                DcVoltage = _contactor ? _cells.Sum(c => (double)c) / 1000 : 0,
                DcCurrent = _current,
                IgbtTemperature = 35 + Math.Abs(_power) * 0.25 + Noise(0.3),
                ChargedKwh = _charged,
                DischargedKwh = _discharged,
                FaultCode = _pcsFault ? (ushort)0x21 : _watchdogTripped ? PcsRegisterMap.WatchdogFaultCode : (ushort)0,
                PowerSetpointKw = _setpoint,
            };
        }
    }

    private void UpdateCells()
    {
        for (var i = 0; i < _cells.Length; i++)
        {
            var volt = Ocv(_soc + _socOffset[i]) - _current * CellResistance + Noise(0.0008);
            if (Scenario == FaultScenario.CellOverVoltage && i == OverVoltageCell)
            {
                volt += Math.Min(_faultSeconds * 0.05, 0.42);
            }
            else if (Scenario == FaultScenario.Imbalance && i == WeakCell)
            {
                volt -= 0.18;
            }

            _cells[i] = (ushort)Math.Round(volt * 1000);
        }
    }

    private void UpdateTemperatures()
    {
        for (var i = 0; i < _temperatures.Length; i++)
        {
            _temperatures[i] = _bodyTemperature + _tempOffset[i];
            if (Scenario == FaultScenario.OverTemperature && i == HotPoint)
            {
                _temperatures[i] += Math.Min(_faultSeconds * 4, 38);
            }
        }
    }

    /// <summary>BMS 自身保护：故障锁存；故障后 5 秒内上位机还没把电流降下来，就自己强制分闸。</summary>
    private void UpdateFaults(double realSeconds)
    {
        if (_cells.Max() > 3680)
        {
            _faults |= BmsFaults.CellOverVoltage;
        }

        if (_cells.Min() < 2500)
        {
            _faults |= BmsFaults.CellUnderVoltage;
        }

        if (_temperatures.Max() > 60)
        {
            _faults |= BmsFaults.OverTemperature;
        }

        if (Scenario == FaultScenario.Insulation)
        {
            _faults |= BmsFaults.InsulationLow;
        }

        if (_faults != BmsFaults.None && Math.Abs(_current) > 5)
        {
            _faultUnderLoadSeconds += realSeconds;
            if (_faultUnderLoadSeconds > 5)
            {
                _contactor = false;
            }
        }
        else
        {
            _faultUnderLoadSeconds = 0;
        }
    }

    private static double Ocv(double soc)
    {
        soc = Math.Clamp(soc, 0, 100);
        for (var i = 1; i < OcvCurve.Length; i++)
        {
            if (soc <= OcvCurve[i].Soc)
            {
                var (s0, v0) = OcvCurve[i - 1];
                var (s1, v1) = OcvCurve[i];
                return v0 + (v1 - v0) * (soc - s0) / (s1 - s0);
            }
        }

        return OcvCurve[^1].Volt;
    }

    private double Noise(double amplitude) => (_random.NextDouble() * 2 - 1) * amplitude;
}

public enum BmsCommandOutcome
{
    Accepted,
    Rejected,
}
