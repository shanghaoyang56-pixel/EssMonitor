using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EssMonitor.Infrastructure;
using EssMonitor.Infrastructure.Control;

namespace EssMonitor.App.ViewModels;

public sealed partial class ScheduleRow : ObservableObject
{
    [ObservableProperty]
    private string _start = "00:00";

    [ObservableProperty]
    private string _end = "01:00";

    [ObservableProperty]
    private string _power = "0";
}

/// <summary>削峰填谷计划编辑。应用时校验格式、重叠和功率范围，通过后立即生效并保存。</summary>
public sealed partial class ScheduleViewModel : ObservableObject
{
    private readonly SettingsStore _store;

    public ScheduleViewModel(SettingsStore store)
    {
        _store = store;
        Current = new PowerSchedule(store.Load().Schedule);
        LoadRows(Current);
    }

    public PowerSchedule Current { get; private set; }

    public ObservableCollection<ScheduleRow> Rows { get; } = [];

    /// <summary>计划生效后触发，由主 ViewModel 交给控制核心，并刷新计划图。</summary>
    public event Action<PowerSchedule>? Applied;

    [ObservableProperty]
    private string _message = "放电填正数，充电填负数；没有安排的时段待机。结束早于开始表示跨零点。";

    [ObservableProperty]
    private bool _hasError;

    [RelayCommand]
    private void Add() => Rows.Add(new ScheduleRow());

    [RelayCommand]
    private void Remove(ScheduleRow? row)
    {
        if (row is not null)
        {
            Rows.Remove(row);
        }
    }

    [RelayCommand]
    private void RestoreDefault() => LoadRows(PowerSchedule.Default);

    [RelayCommand]
    private void Apply()
    {
        var segments = new List<ScheduleSegment>();
        foreach (var row in Rows)
        {
            if (!TryParseTime(row.Start, out var start) || !TryParseTime(row.End, out var end) ||
                !double.TryParse(row.Power, NumberStyles.Float, CultureInfo.InvariantCulture, out var power))
            {
                Show($"格式不对：{row.Start} - {row.End}，{row.Power}。时间写成 08:30，功率写数字", true);
                return;
            }

            segments.Add(new ScheduleSegment(start, end, power));
        }

        var schedule = new PowerSchedule(segments.OrderBy(s => s.Start).ToList());
        if (schedule.Validate() is { } problem)
        {
            Show(problem, true);
            return;
        }

        Current = schedule;
        LoadRows(schedule);
        _store.Save(_store.Load() with { Schedule = schedule.Segments });
        Applied?.Invoke(schedule);
        Show($"已生效并保存（{DateTime.Now:HH:mm:ss}）。控制模式切到“计划”后按此运行", false);
    }

    private void Show(string message, bool error) => (Message, HasError) = (message, error);

    private void LoadRows(PowerSchedule schedule)
    {
        Rows.Clear();
        foreach (var s in schedule.Segments)
        {
            Rows.Add(new ScheduleRow { Start = Format(s.Start), End = Format(s.End), Power = s.PowerKw.ToString(CultureInfo.InvariantCulture) });
        }
    }

    private static string Format(TimeSpan t) => t == TimeSpan.FromDays(1) ? "24:00" : t.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    private static bool TryParseTime(string text, out TimeSpan time)
    {
        text = text.Trim();
        if (text == "24:00")
        {
            time = TimeSpan.FromDays(1);
            return true;
        }

        return TimeSpan.TryParseExact(text, [@"hh\:mm", @"h\:mm"], CultureInfo.InvariantCulture, out time);
    }
}
