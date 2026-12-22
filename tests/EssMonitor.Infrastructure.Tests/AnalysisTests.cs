using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Analysis;

namespace EssMonitor.Infrastructure.Tests;

public sealed class AnalysisTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 0, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void RanksCellsByDeviationFromAverageNotAbsoluteVoltage()
    {
        // 整组电压在大幅变化，第 7 节始终偏低约 40 mV 且在变差，第 3 节只有一次毛刺。
        var samples = Enumerable.Range(0, 40).Select(t =>
        {
            var cells = Enumerable.Repeat((ushort)(3200 + t * 5), 100).ToArray();
            cells[7] -= (ushort)(30 + t / 2);
            cells[3] += (ushort)(t == 20 ? 60 : 0);
            return new CellSample(T0.AddMinutes(t), cells);
        }).ToList();

        var ranked = CellConsistency.Rank(samples);

        Assert.Equal(100, ranked.Count);
        Assert.Equal(7, ranked[0].Index);
        Assert.InRange(ranked[0].MeanMv, -42, -37);
        Assert.InRange(ranked[0].DriftMv, -17, -12); // 偏差在扩大
        Assert.InRange(ranked.Single(c => c.Index == 3).WorstMv, 55, 61);
        Assert.Empty(CellConsistency.Rank([]));
    }

    private static readonly TimeZoneInfo China = TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), null, null);

    private static EnergyReading Reading(double hours, double charged, double discharged, double soc = 50) =>
        new(T0.AddHours(hours), charged, discharged, soc);

    [Fact]
    public void ValuesEnergyByTariffPeriod()
    {
        // 表底不是从 0 开始；谷段充 100，峰段放 90，SOC 回到原点。
        var days = EnergyReport.Build(
        [
            Reading(1, 5000, 4000, 50), Reading(1.05, 5100, 4000, 90),
            Reading(10, 5100, 4000, 90), Reading(10.05, 5100, 4090, 50),
        ], TariffPlan.Default, China);

        var day = Assert.Single(days);
        Assert.Equal((100, 90), (day.ChargedKwh, day.DischargedKwh));
        Assert.Equal(35, day.ChargeCost, 6);
        Assert.Equal(103.5, day.DischargeRevenue, 6);
        Assert.Equal(68.5, day.Profit, 6);
        Assert.Equal(0.9, day.Efficiency!.Value, 6);
        Assert.False(day.HasGap); // 长时间没有数据，但期间电量没有变化，不影响结果
    }

    [Fact]
    public void AccountsForEnergyStillInTheBattery()
    {
        // 充 100 kWh 后还没放：存着的不能算损耗。
        var gained = 95 / EssMonitor.Core.PackLayout.RatedEnergyKwh * 100;
        var day = Assert.Single(EnergyReport.Build([Reading(1, 100, 100, 20), Reading(3, 200, 100, 20 + gained)], TariffPlan.Default, China));
        Assert.Equal(0.95, day.Efficiency!.Value, 6);
        Assert.True(day.HasGap);
    }

    [Fact]
    public void SplitsByLocalDateAndIgnoresMeterReset()
    {
        var days = EnergyReport.Build(
        [
            Reading(23.98, 1000, 500), Reading(24.01, 1010, 500), // 跨过零点
            Reading(30, 3, 2), Reading(30.02, 8, 2),              // 换了设备，表底变小
        ], TariffPlan.Default, China);

        Assert.Equal(2, days.Count);
        Assert.Equal(0, days[0].ChargedKwh);
        Assert.Equal(15, days[1].ChargedKwh);
        Assert.Null(days[1].Efficiency); // 充电量太少
    }

    [Fact]
    public void TariffMustCoverTheWholeDayExactlyOnce()
    {
        Assert.Null(TariffPlan.Default.Validate());
        TimeSpan H(double h) => TimeSpan.FromHours(h);
        Assert.Contains("08:00 没有", new TariffPlan([new(H(22), H(8), "谷", 0.3), new(H(9), H(22), "峰", 1)]).Validate());
        Assert.Contains("07:00 属于多个", new TariffPlan([new(H(22), H(8), "谷", 0.3), new(H(7), H(22), "峰", 1)]).Validate());
        Assert.Contains("无效", new TariffPlan([new(H(0), H(24), "平", -1)]).Validate());
    }
}
