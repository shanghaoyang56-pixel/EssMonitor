using System.Globalization;

namespace EssMonitor.Infrastructure.Analysis;

/// <summary>分时电价的一段：Start ≤ 时刻 &lt; End，End ≤ Start 表示跨零点。</summary>
public sealed record TariffSegment(TimeSpan Start, TimeSpan End, string Name, double Price)
{
    public bool Contains(TimeSpan time) => End > Start ? time >= Start && time < End : time >= Start || time < End;
}

/// <summary>分时电价表，单位 元/kWh。</summary>
public sealed record TariffPlan(IReadOnlyList<TariffSegment> Segments)
{
    /// <summary>示例电价，不是任何地区的真实价格，使用前要按当地电价修改。</summary>
    public static TariffPlan Default { get; } = new(
    [
        new TariffSegment(T(0), T(8), "谷", 0.35),
        new TariffSegment(T(8), T(9), "平", 0.70),
        new TariffSegment(T(9), T(11), "峰", 1.15),
        new TariffSegment(T(11), T(17), "平", 0.70),
        new TariffSegment(T(17), T(21), "峰", 1.15),
        new TariffSegment(T(21), T(24), "平", 0.70),
    ]);

    public TariffSegment At(TimeSpan timeOfDay) => Segments.First(s => s.Contains(timeOfDay));

    /// <summary>检查价格合法，且全天每一分钟恰好属于一段；没有问题返回 null。</summary>
    public string? Validate()
    {
        if (Segments.FirstOrDefault(s => !double.IsFinite(s.Price) || s.Price < 0 || s.Start == s.End || s.Start >= T(24) || s.End > T(24)) is { } bad)
        {
            return string.Create(CultureInfo.InvariantCulture, $"电价时段无效：{bad.Start:hh\\:mm} 起，{bad.Price} 元");
        }

        for (var minute = 0; minute < 24 * 60; minute++)
        {
            var time = TimeSpan.FromMinutes(minute);
            var count = Segments.Count(s => s.Contains(time));
            if (count != 1)
            {
                return $"{time:hh\\:mm} {(count == 0 ? "没有对应的电价" : "属于多个电价时段")}";
            }
        }

        return null;
    }

    private static TimeSpan T(double hours) => TimeSpan.FromHours(hours);
}
