using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EssMonitor.App.Services;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Storage;

namespace EssMonitor.App.ViewModels;

public sealed partial class HistoryViewModel : ObservableObject
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
    private readonly EssRepository _repository;
    private readonly EssRecorder _recorder;
    private readonly IDialogService _dialogs;

    public HistoryViewModel(EssRepository repository, EssRecorder recorder, IDialogService dialogs)
    {
        (_repository, _recorder, _dialogs) = (repository, recorder, dialogs);
        SetRange(TimeSpan.FromHours(1));
    }

    public event Action<IReadOnlyList<EssSample>>? Loaded;

    public ObservableCollection<AlarmRow> Alarms { get; } = [];

    public ObservableCollection<OperationRow> Operations { get; } = [];

    [ObservableProperty]
    private string _from = "";

    [ObservableProperty]
    private string _to = "";

    [ObservableProperty]
    private string _summary = "选择时间段后点击查询";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(QueryCommand), nameof(ExportCommand))]
    private bool _isBusy;

    private bool CanRun => !IsBusy;

    [RelayCommand]
    private Task Last10MinutesAsync() => QueryLastAsync(TimeSpan.FromMinutes(10));

    [RelayCommand]
    private Task Last24HoursAsync() => QueryLastAsync(TimeSpan.FromHours(24));

    private Task QueryLastAsync(TimeSpan span)
    {
        SetRange(span);
        return QueryAsync();
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task QueryAsync() => RunAsync(async (from, to) =>
    {
        var samples = await _repository.QuerySamplesAsync(from, to);
        var alarms = await _repository.QueryAlarmsAsync(from, to);
        var operations = await _repository.QueryOperationsAsync(from, to);

        Loaded?.Invoke(samples);
        Alarms.Clear();
        foreach (var a in alarms)
        {
            Alarms.Add(new AlarmRow(a));
        }

        Operations.Clear();
        foreach (var o in operations)
        {
            Operations.Add(new OperationRow(o));
        }

        Summary = samples.Count == 0
            ? "该时间段没有数据"
            : $"{samples.Count} 个点    SOC {samples.Min(s => s.Soc):0.0}–{samples.Max(s => s.Soc):0.0} %    " +
              $"最大放电 {Math.Max(0, samples.Max(s => s.BatteryPowerKw)):0.0} kW，最大充电 {Math.Max(0, -samples.Min(s => s.BatteryPowerKw)):0.0} kW    " +
              $"最高温度 {samples.Max(s => s.MaxTemperature):0} °C    告警 {alarms.Count(a => !a.Recovered)} 次";
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ExportAsync()
    {
        if (_dialogs.SaveFile("CSV 文件|*.csv", $"ess_{DateTime.Now:yyyyMMdd_HHmmss}.csv") is not { } path)
        {
            return;
        }

        await RunAsync(async (from, to) =>
        {
            var samples = await _repository.QuerySamplesAsync(from, to, int.MaxValue); // 导出不抽稀
            await CsvExporter.ExportAsync(samples, path);
            Summary = $"已导出 {samples.Count} 条到 {path}";
        });
    }

    private async Task RunAsync(Func<DateTimeOffset, DateTimeOffset, Task> action)
    {
        if (!DateTime.TryParseExact(From, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var from) ||
            !DateTime.TryParseExact(To, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var to) || from >= to)
        {
            Summary = $"时间格式应为 {TimeFormat}，且开始早于结束";
            return;
        }

        IsBusy = true;
        try
        {
            await _recorder.FlushAsync();
            await action(from, to);
        }
        catch (Exception ex)
        {
            Summary = $"操作失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SetRange(TimeSpan span)
    {
        var now = DateTime.Now.AddSeconds(1);
        From = (now - span).ToString(TimeFormat, CultureInfo.InvariantCulture);
        To = now.ToString(TimeFormat, CultureInfo.InvariantCulture);
    }
}
