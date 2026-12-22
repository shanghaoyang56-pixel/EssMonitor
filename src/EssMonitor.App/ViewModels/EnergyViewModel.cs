using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EssMonitor.App.Services;
using EssMonitor.Infrastructure;
using EssMonitor.Infrastructure.Analysis;
using EssMonitor.Infrastructure.Storage;

namespace EssMonitor.App.ViewModels;

public sealed record DailyEnergyRow(DailyEnergy Day)
{
    public string Date => Day.Date.ToString("MM-dd");
    public string Charged => Day.ChargedKwh.ToString("0.0");
    public string Discharged => Day.DischargedKwh.ToString("0.0");
    public string Cost => Day.ChargeCost.ToString("0.00");
    public string Revenue => Day.DischargeRevenue.ToString("0.00");
    public string Profit => Day.Profit.ToString("0.00");
    public string Efficiency => Day.Efficiency is { } e ? $"{e:P1}" : "—";
    public string Note => Day.HasGap ? "有数据缺口" : "";
}

public sealed partial class TariffRow : ObservableObject
{
    [ObservableProperty]
    private string _start = "00:00";

    [ObservableProperty]
    private string _end = "24:00";

    [ObservableProperty]
    private string _name = "平";

    [ObservableProperty]
    private string _price = "0.70";
}

/// <summary>电量与收益报表：按天统计充放电量、综合效率和分时电价下的收益。</summary>
public sealed partial class EnergyViewModel : ObservableObject
{
    private readonly EssRepository _repository;
    private readonly EssRecorder _recorder;
    private readonly SettingsStore _store;
    private readonly IDialogService _dialogs;
    private TariffPlan _tariff;
    private IReadOnlyList<DailyEnergy> _days = [];
    private int _range = 7;

    public EnergyViewModel(EssRepository repository, EssRecorder recorder, SettingsStore store, IDialogService dialogs)
    {
        (_repository, _recorder, _store, _dialogs) = (repository, recorder, store, dialogs);
        _tariff = new TariffPlan(store.Load().Tariff);
        LoadTariffRows(_tariff);
    }

    /// <summary>报表更新后触发，由 View 画柱状图。</summary>
    public event Action<IReadOnlyList<DailyEnergy>>? Loaded;

    public ObservableCollection<TariffRow> TariffRows { get; } = [];

    [ObservableProperty]
    private IReadOnlyList<DailyEnergyRow> _rows = [];

    [ObservableProperty]
    private string _chargedText = "—";

    [ObservableProperty]
    private string _dischargedText = "—";

    [ObservableProperty]
    private string _profitText = "—";

    [ObservableProperty]
    private string _efficiencyText = "—";

    [ObservableProperty]
    private string _message = "默认电价只是示例，请按当地电价修改";

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(QueryCommand), nameof(ExportCommand))]
    private bool _isBusy;

    private bool CanRun => !IsBusy;

    /// <summary>查询最近几天，包含今天。</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task QueryAsync(string days)
    {
        _range = int.Parse(days, CultureInfo.InvariantCulture);
        IsBusy = true;
        try
        {
            await _recorder.FlushAsync();
            var from = new DateTimeOffset(DateTime.Today.AddDays(1 - _range));
            var tariff = _tariff;
            _days = await Task.Run(async () => EnergyReport.Build(await _repository.QueryEnergyAsync(from, DateTimeOffset.Now), tariff));
            ShowReport();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        {
            Show($"查询失败：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ExportAsync()
    {
        if (_days.Count == 0)
        {
            Show("没有可导出的数据，请先查询", true);
            return;
        }

        if (_dialogs.SaveFile("CSV 文件|*.csv", $"energy_{DateTime.Now:yyyyMMdd}.csv") is not { } path)
        {
            return;
        }

        try
        {
            await CsvExporter.ExportAsync(_days, path);
            Show($"已导出到 {path}", false);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Show($"导出失败：{ex.Message}", true);
        }
    }

    [RelayCommand]
    private void AddTariff() => TariffRows.Add(new TariffRow());

    [RelayCommand]
    private void RemoveTariff(TariffRow? row)
    {
        if (row is not null)
        {
            TariffRows.Remove(row);
        }
    }

    [RelayCommand]
    private async Task ApplyTariffAsync()
    {
        var segments = new List<TariffSegment>();
        foreach (var row in TariffRows)
        {
            if (!TimeText.TryParse(row.Start, out var start) || !TimeText.TryParse(row.End, out var end) ||
                !double.TryParse(row.Price, NumberStyles.Float, CultureInfo.InvariantCulture, out var price))
            {
                Show($"格式不对：{row.Start} - {row.End}，{row.Price}", true);
                return;
            }

            segments.Add(new TariffSegment(start, end, row.Name.Trim(), price));
        }

        var plan = new TariffPlan(segments.OrderBy(s => s.Start).ToList());
        if (plan.Validate() is { } problem)
        {
            Show(problem, true);
            return;
        }

        _tariff = plan;
        LoadTariffRows(plan);
        _store.Save(_store.Load() with { Tariff = plan.Segments });
        await QueryAsync(_range.ToString(CultureInfo.InvariantCulture));
        Show("电价已保存，报表已按新电价重新计算", false);
    }

    private void ShowReport()
    {
        Rows = _days.Reverse().Select(d => new DailyEnergyRow(d)).ToList();
        ChargedText = $"{_days.Sum(d => d.ChargedKwh):0.0} kWh";
        DischargedText = $"{_days.Sum(d => d.DischargedKwh):0.0} kWh";
        ProfitText = $"{_days.Sum(d => d.Profit):0.00} 元";

        // 平均效率按充电量加权，充得少的日子影响也小。
        var valid = _days.Where(d => d.Efficiency is not null).ToList();
        EfficiencyText = valid.Count == 0 ? "—" : $"{valid.Sum(d => d.Efficiency!.Value * d.ChargedKwh) / valid.Sum(d => d.ChargedKwh):P1}";
        Loaded?.Invoke(_days);
    }

    private void Show(string message, bool error) => (Message, HasError) = (message, error);

    private void LoadTariffRows(TariffPlan plan)
    {
        TariffRows.Clear();
        foreach (var s in plan.Segments)
        {
            TariffRows.Add(new TariffRow
            {
                Start = TimeText.Format(s.Start), End = TimeText.Format(s.End), Name = s.Name,
                Price = s.Price.ToString("0.00##", CultureInfo.InvariantCulture),
            });
        }
    }
}
