using EssMonitor.Core;

namespace EssMonitor.Infrastructure.Analysis;

/// <summary>某一时刻的累计电量表底和 SOC。</summary>
public sealed record EnergyReading(DateTimeOffset Time, double ChargedKwh, double DischargedKwh, double Soc);

/// <param name="Efficiency">综合效率 0–1；充电量太少、算出来没有意义时为 null。</param>
/// <param name="HasGap">当天有超过 5 分钟的数据缺口，缺口内的电量按恢复时刻的电价计，金额可能有偏差。</param>
public sealed record DailyEnergy(
    DateOnly Date, double ChargedKwh, double DischargedKwh, double ChargeCost, double DischargeRevenue, double? Efficiency, bool HasGap)
{
    public double Profit => DischargeRevenue - ChargeCost;
}

/// <summary>
/// 日电量与收益统计。电量取 PCS 累计表底的差值，而不是对功率积分：
/// 上位机离线期间设备可能还在充放电，积分会漏掉这部分，表底差值不会。
/// </summary>
public static class EnergyReport
{
    private static readonly TimeSpan GapThreshold = TimeSpan.FromMinutes(5);

    /// <summary>充电量低于额定容量的 10% 时不计算效率。</summary>
    private const double MinimumChargeKwh = PackLayout.RatedEnergyKwh * 0.1;

    /// <param name="readings">按时间升序。</param>
    /// <param name="zone">按哪个时区划分日期和电价时段，默认本机时区。</param>
    public static IReadOnlyList<DailyEnergy> Build(IReadOnlyList<EnergyReading> readings, TariffPlan tariff, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var days = new SortedDictionary<DateOnly, Accumulator>();
        for (var i = 0; i < readings.Count; i++)
        {
            var current = readings[i];
            var local = TimeZoneInfo.ConvertTime(current.Time, zone);
            var date = DateOnly.FromDateTime(local.DateTime);
            if (!days.TryGetValue(date, out var day))
            {
                days[date] = day = new Accumulator { FirstSoc = i > 0 ? readings[i - 1].Soc : current.Soc };
            }

            day.LastSoc = current.Soc;
            if (i == 0)
            {
                continue;
            }

            var previous = readings[i - 1];
            var charged = current.ChargedKwh - previous.ChargedKwh;
            var discharged = current.DischargedKwh - previous.DischargedKwh;
            if (charged < 0 || discharged < 0)
            {
                continue; // 表底变小说明换过设备或清过零，从新表底重新开始
            }

            var price = tariff.At(local.TimeOfDay).Price;
            day.Charged += charged;
            day.Discharged += discharged;
            day.Cost += charged * price;
            day.Revenue += discharged * price;
            day.HasGap |= current.Time - previous.Time > GapThreshold && charged + discharged > 0;
        }

        return days.Select(d => d.Value.ToDaily(d.Key)).ToList();
    }

    private sealed class Accumulator
    {
        public double Charged, Discharged, Cost, Revenue, FirstSoc, LastSoc;
        public bool HasGap;

        public DailyEnergy ToDaily(DateOnly date)
        {
            // 一天结束时电池里比开始时多存（或少存）的电量要折算进去，否则没放完的电会被当成损耗。
            var stored = (LastSoc - FirstSoc) / 100 * PackLayout.RatedEnergyKwh;
            double? efficiency = Charged >= MinimumChargeKwh ? (Discharged + stored) / Charged : null;
            return new DailyEnergy(date, Charged, Discharged, Cost, Revenue, efficiency, HasGap);
        }
    }
}
