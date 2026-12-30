using System.Globalization;
using EssMonitor.Core;
using EssMonitor.Core.Models;

namespace EssMonitor.Infrastructure.Control;

/// <summary>功率限制结果。Reason 为空表示没有被限制。</summary>
public sealed record PowerLimit(double PowerKw, string? Reason);

/// <summary>
/// 功率限制器：把期望功率收窄到设备允许的范围。放电为正，充电为负。
/// 依次考虑 PCS 额定功率、BMS 实时允许电流、SOC 上下限（带 2% 回差，避免在边界反复启停）。
/// </summary>
public sealed class PowerLimiter
{
    private const double SocHysteresis = 2;
    private bool _dischargeBlocked;
    private bool _chargeBlocked;

    public double MinSoc { get; set; } = 10;
    public double MaxSoc { get; set; } = 95;

    public PowerLimit Limit(double requestedKw, BmsSnapshot bms)
    {
        if (!double.IsFinite(requestedKw))
        {
            return new PowerLimit(0, "功率设定不是有效数字");
        }

        _dischargeBlocked = bms.Soc <= MinSoc || (_dischargeBlocked && bms.Soc < MinSoc + SocHysteresis);
        _chargeBlocked = bms.Soc >= MaxSoc || (_chargeBlocked && bms.Soc > MaxSoc - SocHysteresis);

        if (requestedKw > 0 && _dischargeBlocked)
        {
            return new PowerLimit(0, $"SOC {bms.Soc:0.0}% 已到下限，禁止放电");
        }

        if (requestedKw < 0 && _chargeBlocked)
        {
            return new PowerLimit(0, $"SOC {bms.Soc:0.0}% 已到上限，禁止充电");
        }

        var allowedCurrent = requestedKw >= 0 ? bms.MaxDischargeCurrent : bms.MaxChargeCurrent;
        var bmsLimit = Math.Max(0, allowedCurrent * bms.Voltage / 1000);
        var magnitude = Math.Abs(requestedKw);
        var limit = Math.Min(PackLayout.RatedPowerKw, bmsLimit);
        if (magnitude <= limit)
        {
            return new PowerLimit(requestedKw, null);
        }

        // 向下取到 0.1 kW（寄存器精度），保证不会因为四舍五入超过限值。
        var limited = Math.Floor(limit * 10) / 10;
        return new PowerLimit(Math.Sign(requestedKw) * limited,
            bmsLimit < PackLayout.RatedPowerKw ? $"受 BMS 允许电流 {allowedCurrent:0.0} A 限制" : "超过 PCS 额定功率");
    }
}

/// <summary>计划里的一段：Start ≤ 时刻 &lt; End 时按 PowerKw 运行；End ≤ Start 表示跨零点。</summary>
public sealed record ScheduleSegment(TimeSpan Start, TimeSpan End, double PowerKw)
{
    public bool Contains(TimeSpan time) => End > Start ? time >= Start && time < End : time >= Start || time < End;

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Start:hh\\:mm}-{End:hh\\:mm} {(PowerKw < 0 ? "充电" : PowerKw > 0 ? "放电" : "待机")} {Math.Abs(PowerKw):0.#} kW");
}

/// <summary>削峰填谷计划：低谷充电、高峰放电，没有安排的时段待机。</summary>
public sealed record PowerSchedule(IReadOnlyList<ScheduleSegment> Segments)
{
    /// <summary>示例：夜间低谷充电，上午和傍晚高峰放电。实际时段以当地分时电价为准。</summary>
    public static PowerSchedule Default { get; } = new(
    [
        new ScheduleSegment(new TimeSpan(0, 0, 0), new TimeSpan(6, 0, 0), -35),
        new ScheduleSegment(new TimeSpan(9, 0, 0), new TimeSpan(11, 0, 0), 80),
        new ScheduleSegment(new TimeSpan(12, 0, 0), new TimeSpan(14, 0, 0), -80),
        new ScheduleSegment(new TimeSpan(17, 0, 0), new TimeSpan(20, 0, 0), 60),
    ]);

    public double PowerAt(TimeSpan timeOfDay) => Segments.FirstOrDefault(s => s.Contains(timeOfDay))?.PowerKw ?? 0;

    /// <summary>检查时段是否重叠、功率是否超限；没有问题返回 null。</summary>
    public string? Validate()
    {
        foreach (var s in Segments)
        {
            if (s.Start == s.End || s.Start < TimeSpan.Zero || s.End < TimeSpan.Zero ||
                s.Start >= TimeSpan.FromDays(1) || s.End > TimeSpan.FromDays(1))
            {
                return $"时段无效：{s}";
            }

            if (!(Math.Abs(s.PowerKw) <= PackLayout.RatedPowerKw)) // 写成取反，NaN 也算超限
            {
                return $"功率超过额定 {PackLayout.RatedPowerKw} kW：{s}";
            }
        }

        for (var i = 0; i < Segments.Count; i++)
        {
            for (var j = i + 1; j < Segments.Count; j++)
            {
                if (Segments[i].Contains(Segments[j].Start) || Segments[j].Contains(Segments[i].Start))
                {
                    return $"时段重叠：{Segments[i]} 与 {Segments[j]}";
                }
            }
        }

        return null;
    }
}
