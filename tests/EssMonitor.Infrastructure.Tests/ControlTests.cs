using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Control;

namespace EssMonitor.Infrastructure.Tests;

public class PowerLimiterTests
{
    private static BmsSnapshot Bms(double soc = 50, double charge = 140, double discharge = 140) =>
        new() { Voltage = 768, Soc = soc, MaxChargeCurrent = charge, MaxDischargeCurrent = discharge };

    [Theory]
    [InlineData(80)]
    [InlineData(-80)]
    [InlineData(0)]
    public void WithinLimitsPassesThrough(double kw)
    {
        Assert.Equal(new PowerLimit(kw, null), new PowerLimiter().Limit(kw, Bms()));
    }

    [Theory]
    [InlineData(150, 100)]
    [InlineData(-150, -100)]
    public void ClampsToRatedPower(double requested, double expected)
    {
        var result = new PowerLimiter().Limit(requested, Bms());
        Assert.Equal(expected, result.PowerKw);
        Assert.Contains("额定", result.Reason);
    }

    [Fact]
    public void UsesTheLimitForTheActualDirection()
    {
        var bms = Bms(charge: 50, discharge: 140);
        // 768 V × 50 A = 38.4 kW
        Assert.Equal(-38.4, new PowerLimiter().Limit(-80, bms).PowerKw, 6);
        Assert.Equal(80, new PowerLimiter().Limit(80, bms).PowerKw);
    }

    [Fact]
    public void ZeroCurrentLimitStopsPower()
    {
        Assert.Equal(0, new PowerLimiter().Limit(-80, Bms(charge: 0)).PowerKw);
    }

    [Fact]
    public void SocWindowBlocksOnlyOneDirection()
    {
        var limiter = new PowerLimiter { MinSoc = 10, MaxSoc = 95 };
        Assert.Equal(0, limiter.Limit(50, Bms(soc: 10)).PowerKw);
        Assert.Equal(-50, limiter.Limit(-50, Bms(soc: 10)).PowerKw);
        Assert.Equal(0, limiter.Limit(-50, Bms(soc: 95)).PowerKw);
        Assert.Equal(50, limiter.Limit(50, Bms(soc: 95)).PowerKw);
    }

    [Fact]
    public void SocWindowHasHysteresis()
    {
        var limiter = new PowerLimiter { MinSoc = 10 };
        Assert.Equal(0, limiter.Limit(50, Bms(soc: 9.9)).PowerKw);
        Assert.Equal(0, limiter.Limit(50, Bms(soc: 11)).PowerKw);   // 刚过下限仍不允许
        Assert.Equal(50, limiter.Limit(50, Bms(soc: 12)).PowerKw);
        Assert.Equal(50, limiter.Limit(50, Bms(soc: 11)).PowerKw);  // 解除后直到再次碰到下限才禁止
    }
}

public class PowerScheduleTests
{
    private static ScheduleSegment Segment(int startHour, int endHour, double kw) =>
        new(TimeSpan.FromHours(startHour), TimeSpan.FromHours(endHour), kw);

    [Theory]
    [InlineData(8, 0)]
    [InlineData(9, 80)]
    [InlineData(10.99, 80)]
    [InlineData(11, 0)]
    public void StartIsInclusiveAndEndIsExclusive(double hour, double expected)
    {
        Assert.Equal(expected, new PowerSchedule([Segment(9, 11, 80)]).PowerAt(TimeSpan.FromHours(hour)));
    }

    [Fact]
    public void SegmentCanCrossMidnight()
    {
        var schedule = new PowerSchedule([Segment(22, 6, -35)]);
        Assert.Equal(-35, schedule.PowerAt(TimeSpan.FromHours(23)));
        Assert.Equal(-35, schedule.PowerAt(TimeSpan.FromHours(3)));
        Assert.Equal(0, schedule.PowerAt(TimeSpan.FromHours(12)));
    }

    [Fact]
    public void DefaultScheduleIsValid() => Assert.Null(PowerSchedule.Default.Validate());

    [Fact]
    public void ValidationFindsProblems()
    {
        Assert.Contains("重叠", new PowerSchedule([Segment(9, 12, 50), Segment(11, 13, -50)]).Validate());
        Assert.Contains("重叠", new PowerSchedule([Segment(22, 6, -35), Segment(5, 7, 50)]).Validate());
        Assert.Contains("额定", new PowerSchedule([Segment(9, 12, 150)]).Validate());
        Assert.Contains("无效", new PowerSchedule([Segment(9, 9, 50)]).Validate());
        Assert.Contains("额定", new PowerSchedule([Segment(9, 12, double.NaN)]).Validate());
        Assert.Null(new PowerSchedule([Segment(9, 12, 50), Segment(12, 13, -50)]).Validate()); // 首尾相接不算重叠
    }
}

public class AlarmEngineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);

    private static AlarmInput Input(int maxCell = 3310, double soc = 50, BmsFaults faults = BmsFaults.None) => new(
        new BmsSnapshot
        {
            Voltage = 790, Soc = soc, MaxCellMv = maxCell, MinCellMv = maxCell - 10, MaxTemperature = 28, MinTemperature = 25,
            InsulationKohm = 2000, Faults = faults, MaxCellIndex = 77,
        },
        new PcsSnapshot { RunState = PcsRunState.Running }, true, true);

    [Fact]
    public void NormalDataHasNoAlarm()
    {
        var engine = new AlarmEngine();
        for (var i = 0; i < 20; i++)
        {
            Assert.Empty(engine.Evaluate(Input(), T0.AddSeconds(i)));
        }
    }

    [Fact]
    public void ShortSpikeIsIgnored()
    {
        var engine = new AlarmEngine();
        Assert.Empty(engine.Evaluate(Input(3700), T0));
        Assert.Empty(engine.Evaluate(Input(), T0.AddMilliseconds(200)));
        Assert.Empty(engine.Evaluate(Input(3700), T0.AddMilliseconds(400))); // 重新计时
        Assert.Empty(engine.Evaluate(Input(3700), T0.AddMilliseconds(600)));
    }

    [Fact]
    public void ClockRollbackOnlyRestartsTheDelay()
    {
        var engine = new AlarmEngine();
        Assert.Empty(engine.Evaluate(Input(3700), T0));
        var back = T0.AddHours(-1);
        Assert.Empty(engine.Evaluate(Input(3700), back));
        Assert.Contains(engine.Evaluate(Input(3700), back.AddSeconds(1)), e => e.Code == "CELL_OV_2");
    }

    [Fact]
    public void TwoLevelsFireSeparatelyAndOnlyOnce()
    {
        var engine = new AlarmEngine();
        var events = Enumerable.Range(0, 20).SelectMany(i => engine.Evaluate(Input(3700), T0.AddMilliseconds(200 * i))).ToList();

        Assert.Equal(["CELL_OV_2", "CELL_OV_1"], events.Select(e => e.Code));
        Assert.Contains("2#包 第 30 节", events[0].Message);
        Assert.Equal("CELL_OV_2", engine.FirstCritical?.Code);
    }

    [Fact]
    public void RecoveryNeedsHysteresis()
    {
        var engine = new AlarmEngine();
        engine.Evaluate(Input(3620), T0);
        Assert.Single(engine.Evaluate(Input(3620), T0.AddSeconds(1)));

        Assert.Empty(engine.Evaluate(Input(3595), T0.AddSeconds(2))); // 低于 3600，但没超过 20 mV 回差
        var recovered = Assert.Single(engine.Evaluate(Input(3580), T0.AddSeconds(3)));
        Assert.True(recovered.Recovered);
        Assert.Empty(engine.Active);
    }

    [Fact]
    public void BmsFaultFiresImmediatelyWithReadableText()
    {
        var alarm = Assert.Single(new AlarmEngine().Evaluate(Input(faults: BmsFaults.OverCurrent | BmsFaults.InsulationLow), T0));
        Assert.Equal(AlarmLevel.Critical, alarm.Level);
        Assert.Contains("过流、绝缘低", alarm.Message);
    }

    [Fact]
    public void MissingDataKeepsAlarmsInsteadOfClearingThem()
    {
        var engine = new AlarmEngine();
        engine.Evaluate(Input(3700), T0);
        engine.Evaluate(Input(3700), T0.AddSeconds(2));

        // BMS 掉线后没有电压数据，过压告警不能因此自动恢复。
        var events = engine.Evaluate(new AlarmInput(null, null, false, true), T0.AddSeconds(3));

        Assert.Equal(AlarmEngine.BmsOfflineCode, Assert.Single(events).Code);
        Assert.Contains(engine.Active, a => a.Code == "CELL_OV_2");
    }
}
