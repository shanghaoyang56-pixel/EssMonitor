using EssMonitor.Core.Models;

namespace EssMonitor.Infrastructure.Analysis;

/// <param name="Index">电芯下标，从 0 开始。</param>
/// <param name="MeanMv">相对同一时刻平均电压的偏差，对时间取平均。</param>
/// <param name="WorstMv">偏差最大的一次（带符号）。</param>
/// <param name="DriftMv">后四分之一时段的平均偏差减去前四分之一，反映偏差是在扩大还是稳定。</param>
public sealed record CellDeviation(int Index, double MeanMv, double WorstMv, double DriftMv);

/// <summary>
/// 电芯一致性分析。看的是每节电芯相对同一时刻平均值的偏差，而不是绝对电压：
/// 充放电时所有电芯一起升降，只有偏差才能反映某一节是否异常。
/// </summary>
public static class CellConsistency
{
    /// <summary>计算每节电芯的偏差，按平均偏差的绝对值从大到小排列。</summary>
    public static IReadOnlyList<CellDeviation> Rank(IReadOnlyList<CellSample> samples)
    {
        if (samples.Count == 0)
        {
            return [];
        }

        var count = samples[0].CellsMv.Count;
        var averages = samples.Select(s => s.CellsMv.Average(c => (double)c)).ToArray();
        var quarter = Math.Max(1, samples.Count / 4);
        var result = new List<CellDeviation>(count);
        for (var cell = 0; cell < count; cell++)
        {
            double sum = 0, worst = 0, head = 0, tail = 0;
            for (var i = 0; i < samples.Count; i++)
            {
                var deviation = samples[i].CellsMv[cell] - averages[i];
                sum += deviation;
                worst = Math.Abs(deviation) > Math.Abs(worst) ? deviation : worst;
                head += i < quarter ? deviation : 0;
                tail += i >= samples.Count - quarter ? deviation : 0;
            }

            result.Add(new CellDeviation(cell, sum / samples.Count, worst, (tail - head) / quarter));
        }

        return result.OrderByDescending(c => Math.Abs(c.MeanMv)).ToList();
    }
}
