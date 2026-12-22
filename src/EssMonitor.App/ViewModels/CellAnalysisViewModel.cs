using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EssMonitor.Core;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Analysis;
using EssMonitor.Infrastructure.Storage;

namespace EssMonitor.App.ViewModels;

public sealed record CellDeviationRow(int Rank, CellDeviation Cell)
{
    public string Name => PackLayout.DescribeCell(Cell.Index);
    public string Mean => $"{Cell.MeanMv:+0.0;-0.0;0.0}";
    public string Worst => $"{Cell.WorstMv:+0;-0;0}";
    public string Drift => $"{Cell.DriftMv:+0.0;-0.0;0.0}";
}

/// <summary>电芯一致性分析：找出长期偏离平均值的电芯，并查看单节电芯的历史曲线。</summary>
public sealed partial class CellAnalysisViewModel(EssRepository repository, EssRecorder recorder) : ObservableObject
{
    private const int MaxRows = 30;
    private IReadOnlyList<CellSample> _samples = [];

    /// <summary>选中的电芯变化时触发，由 View 画图。</summary>
    public event Action<IReadOnlyList<CellSample>, int>? CellSelected;

    [ObservableProperty]
    private IReadOnlyList<CellDeviationRow> _rows = [];

    [ObservableProperty]
    private CellDeviationRow? _selected;

    [ObservableProperty]
    private string _summary = "选择时间范围开始分析。单体电压每 30 秒记录一次。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand))]
    private bool _isBusy;

    private bool CanAnalyze => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private async Task AnalyzeAsync(string hours)
    {
        IsBusy = true;
        try
        {
            await recorder.FlushAsync();
            var to = DateTimeOffset.Now;
            var span = TimeSpan.FromHours(int.Parse(hours));

            // 几千组 × 240 节的计算放到后台线程。
            var (samples, ranked) = await Task.Run(async () =>
            {
                var data = await repository.QueryCellsAsync(to - span, to);
                return (data, CellConsistency.Rank(data));
            });

            _samples = samples;
            Rows = ranked.Take(MaxRows).Select((c, i) => new CellDeviationRow(i + 1, c)).ToList();
            Summary = samples.Count == 0
                ? "该时间段没有单体电压记录"
                : $"{samples[0].Time.LocalDateTime:MM-dd HH:mm} 至 {samples[^1].Time.LocalDateTime:MM-dd HH:mm}，{samples.Count} 组数据，列出偏差最大的 {Rows.Count} 节";
            Selected = Rows.FirstOrDefault();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        {
            Summary = $"查询失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedChanged(CellDeviationRow? value)
    {
        if (value is not null)
        {
            CellSelected?.Invoke(_samples, value.Cell.Index);
        }
    }
}
