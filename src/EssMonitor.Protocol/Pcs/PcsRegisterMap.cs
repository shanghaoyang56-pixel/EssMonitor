using EssMonitor.Core.Models;

namespace EssMonitor.Protocol.Pcs;

/// <summary>
/// PCS 的 Modbus TCP 保持寄存器表，地址从 0 开始，32 位数高字在前。完整表格见 docs/protocol.md。
/// 0–12 为只读测量区，100–104 为控制区。
/// </summary>
public static class PcsRegisterMap
{
    public const byte UnitId = 1;

    public const ushort MeasurementStart = 0;
    public const ushort MeasurementLength = 13;

    /// <summary>写 1 启动，写 0 停机。</summary>
    public const ushort RunCommand = 100;

    /// <summary>有功功率设定，int16，×0.1 kW，放电为正。</summary>
    public const ushort PowerSetpoint = 101;

    /// <summary>写 1 复位故障，PCS 处理后清零。</summary>
    public const ushort FaultReset = 102;

    /// <summary>上位机心跳：每次写一个和上次不同的值，间隔为看门狗时限的 1/4，最长 1 秒。</summary>
    public const ushort Heartbeat = 103;

    /// <summary>
    /// 看门狗时限（秒），0 为关闭。运行中超过时限没有收到新的心跳，PCS 自行停机并报故障码 0x90，
    /// 防止上位机崩溃或网线断开后设备按最后一次的功率一直运行。
    /// </summary>
    public const ushort WatchdogTimeout = 104;

    /// <summary>看门狗停机的故障码。</summary>
    public const ushort WatchdogFaultCode = 0x90;

    public const ushort ControlStart = RunCommand;
    public const ushort ControlLength = 5;

    public static ushort EncodeSetpoint(double kw) =>
        unchecked((ushort)(short)Math.Clamp(Math.Round(kw * 10), short.MinValue, short.MaxValue));

    public static double DecodeSetpoint(ushort raw) => unchecked((short)raw) / 10.0;

    public static ushort[] EncodeMeasurements(PcsSnapshot s)
    {
        static ushort U(double v) => (ushort)Math.Clamp(Math.Round(v), 0, ushort.MaxValue);
        static ushort S(double v) => unchecked((ushort)(short)Math.Clamp(Math.Round(v), short.MinValue, short.MaxValue));

        var charged = (uint)Math.Round(s.ChargedKwh * 10);
        var discharged = (uint)Math.Round(s.DischargedKwh * 10);
        return
        [
            (ushort)s.RunState,
            S(s.ActivePowerKw * 10),
            S(s.ReactivePowerKvar * 10),
            U(s.GridVoltage * 10),
            U(s.GridFrequency * 100),
            U(s.DcVoltage * 10),
            S(s.DcCurrent * 10),
            S(s.IgbtTemperature * 10),
            (ushort)(charged >> 16), (ushort)charged,
            (ushort)(discharged >> 16), (ushort)discharged,
            s.FaultCode,
        ];
    }

    public static PcsSnapshot DecodeMeasurements(ReadOnlySpan<ushort> r, ushort setpoint, DateTimeOffset time)
    {
        if (r.Length < MeasurementLength)
        {
            throw new InvalidDataException($"测量区应为 {MeasurementLength} 个寄存器，实际 {r.Length} 个");
        }

        static double S(ushort v) => unchecked((short)v);

        return new PcsSnapshot
        {
            Time = time,
            RunState = (PcsRunState)r[0],
            ActivePowerKw = S(r[1]) / 10,
            ReactivePowerKvar = S(r[2]) / 10,
            GridVoltage = r[3] / 10.0,
            GridFrequency = r[4] / 100.0,
            DcVoltage = r[5] / 10.0,
            DcCurrent = S(r[6]) / 10,
            IgbtTemperature = S(r[7]) / 10,
            ChargedKwh = ((uint)r[8] << 16 | r[9]) / 10.0,
            DischargedKwh = ((uint)r[10] << 16 | r[11]) / 10.0,
            FaultCode = r[12],
            PowerSetpointKw = DecodeSetpoint(setpoint),
        };
    }
}
