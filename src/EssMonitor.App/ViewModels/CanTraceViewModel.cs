using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EssMonitor.App.Services;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Can;

namespace EssMonitor.App.ViewModels;

public sealed partial class CanTraceItem(uint id, string name) : ObservableObject
{
    public uint Id { get; } = id;
    public string IdText { get; } = id.ToString("X8");
    public string Name { get; } = name;

    [ObservableProperty]
    private string _direction = "";

    [ObservableProperty]
    private long _count;

    [ObservableProperty]
    private string _period = "—";

    [ObservableProperty]
    private string _data = "";

    [ObservableProperty]
    private string _decoded = "";
}

/// <summary>
/// CAN 报文监视：每个 ID 一行，显示次数、周期、最新数据和 DBC 解析结果（类似 CANalyzer 的固定视图）。
/// 接收线程只更新字典，界面每 500 ms 刷新一次，报文再多也不会卡界面。
/// </summary>
public sealed partial class CanTraceViewModel(IDialogService dialogs) : ObservableObject
{
    private sealed class Entry
    {
        public required CanFrame Frame;
        public required string Direction;
        public long Count;
        public long LastTimestamp;
        public double PeriodMs;
    }

    private readonly ConcurrentDictionary<uint, Entry> _entries = new();
    private readonly Dictionary<uint, CanTraceItem> _items = [];
    private volatile AscRecorder? _recorder;

    /// <summary>解析用的 DBC，连接时设为实际使用的那份。</summary>
    public DbcDatabase Dbc { get; set; } = BmsProtocol.Dbc;

    public ObservableCollection<CanTraceItem> Items { get; } = [];

    /// <summary>隐藏 68 个电芯、温度分帧，只看汇总报文。</summary>
    [ObservableProperty]
    private bool _hideCellFrames = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordButtonText))]
    private bool _isRecording;

    public string RecordButtonText => IsRecording ? "停止录制" : "录制为 ASC";

    [ObservableProperty]
    private string _recordText = "ASC 文件可用 CANoe、CANalyzer 等工具打开";

    [RelayCommand]
    private async Task ToggleRecordingAsync()
    {
        if (IsRecording)
        {
            await StopRecordingAsync();
        }
        else if (dialogs.SaveFile("CAN 报文 ASC|*.asc", $"can_{DateTime.Now:yyyyMMdd_HHmmss}.asc") is { } path)
        {
            StartRecording(path);
        }
    }

    public void StartRecording(string path)
    {
        try
        {
            _recorder = new AscRecorder(path);
            (IsRecording, RecordText) = (true, $"正在录制：{path}");
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            RecordText = $"无法录制：{ex.Message}";
        }
    }

    public async Task StopRecordingAsync()
    {
        if (_recorder is { } recorder)
        {
            _recorder = null;
            IsRecording = false;
            await recorder.DisposeAsync();
            RecordText = recorder.Error is { } error ? $"录制中断：{error}" : $"已录制 {recorder.Count} 帧";
        }
    }

    partial void OnHideCellFramesChanged(bool value) => Rebuild();

    [RelayCommand]
    private void Clear()
    {
        _entries.Clear();
        Rebuild();
    }

    /// <summary>接收线程上调用。</summary>
    public void OnFrame(CanFrame frame, string direction)
    {
        _recorder?.Write(frame, transmitted: direction == "TX");
        var now = Stopwatch.GetTimestamp();
        var entry = _entries.GetOrAdd(frame.Id, _ => new Entry { Frame = frame, Direction = direction });
        lock (entry)
        {
            if (entry.Count > 0)
            {
                var period = Stopwatch.GetElapsedTime(entry.LastTimestamp, now).TotalMilliseconds;
                entry.PeriodMs = entry.Count == 1 ? period : entry.PeriodMs * 0.8 + period * 0.2;
            }

            entry.Frame = frame;
            entry.LastTimestamp = now;
            entry.Count++;
        }
    }

    /// <summary>UI 线程上定时调用。</summary>
    public void Refresh()
    {
        foreach (var (id, entry) in _entries)
        {
            if (HideCellFrames && IsCellFrame(id))
            {
                continue;
            }

            CanFrame frame;
            double period;
            long count;
            lock (entry)
            {
                (frame, period, count) = (entry.Frame, entry.PeriodMs, entry.Count);
            }

            if (!_items.TryGetValue(id, out var item))
            {
                item = new CanTraceItem(id, DescribeName(frame));
                _items.Add(id, item);
                var index = 0;
                while (index < Items.Count && Items[index].Id < id)
                {
                    index++;
                }

                Items.Insert(index, item);
            }

            item.Direction = entry.Direction;
            item.Count = count;
            item.Period = count > 1 ? $"{period:0} ms" : "—";
            item.Data = string.Join(' ', frame.Data.Select(b => b.ToString("X2")));
            item.Decoded = Decode(frame);
        }
    }

    private void Rebuild()
    {
        _items.Clear();
        Items.Clear();
        Refresh();
    }

    private static bool IsCellFrame(uint id) =>
        id - BmsProtocol.CellVoltageBaseId < BmsProtocol.CellFrameCount ||
        id - BmsProtocol.TemperatureBaseId < BmsProtocol.TemperatureFrameCount;

    private string DescribeName(CanFrame frame) =>
        Dbc.Find(frame)?.Name
        ?? (frame.Id - BmsProtocol.CellVoltageBaseId is var c and < BmsProtocol.CellFrameCount ? $"CellVoltages[{c}]"
            : frame.Id - BmsProtocol.TemperatureBaseId is var t and < BmsProtocol.TemperatureFrameCount ? $"Temperatures[{t}]"
            : "未知");

    private string Decode(CanFrame frame)
    {
        if (Dbc.Find(frame) is not { } message || frame.Data.Length < message.Length)
        {
            return "";
        }

        return string.Join("  ", message.Signals.Values.Select(s =>
            $"{s.Name}={s.Decode(frame.Data).ToString("0.###", CultureInfo.InvariantCulture)}{s.Unit.Replace("degC", "°C")}"));
    }
}
