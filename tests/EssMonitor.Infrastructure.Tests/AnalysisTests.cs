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
}
