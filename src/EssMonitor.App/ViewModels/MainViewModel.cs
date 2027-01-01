using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EssMonitor.App.Services;
using EssMonitor.Core;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Infrastructure.Cloud;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Storage;
using EssMonitor.Protocol.Bms;
using Microsoft.Extensions.Logging;

namespace EssMonitor.App.ViewModels;

public sealed record AlarmRow(AlarmEvent Alarm)
{
    public string Time => Alarm.Time.LocalDateTime.ToString("MM-dd HH:mm:ss");
    public string Kind => Alarm.Recovered ? "恢复" : "告警";
    public string Level => Alarm.Level == AlarmLevel.Critical ? "二级" : "一级";
    public string Code => Alarm.Code;
    public string Message => Alarm.Message;
    public bool IsCritical => !Alarm.Recovered && Alarm.Level == AlarmLevel.Critical;
    public bool IsRecovered => Alarm.Recovered;
}

public sealed record OperationRow(OperationLog Log)
{
    public string Time => Log.Time.LocalDateTime.ToString("MM-dd HH:mm:ss");
    public string Action => Log.Action;
    public string Result => Log.Result;
}

/// <summary>
/// 主界面。控制核心在后台线程运行，事件只入队；UI 线程每 200 ms 取一次状态刷新界面。
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxLogRows = 500;

    private readonly ILoggerFactory _loggers;
    private readonly EssRecorder _recorder;
    private readonly IDialogService _dialogs;
    private readonly SettingsStore _store;
    private readonly DispatcherTimer _timer;
    private readonly ConcurrentQueue<AlarmEvent> _alarmQueue = new();
    private readonly ConcurrentQueue<OperationLog> _operationQueue = new();
    private readonly ConcurrentQueue<EssSample> _sampleQueue = new();
    private readonly string _databasePath;
    private EssStation? _station;
    private volatile MqttUplink? _uplink;
    private MqttOptions? _mqttOptions;
    private Task _uplinkClosing = Task.CompletedTask;
    private int _tick;

    public MainViewModel(ILoggerFactory loggers, EssRecorder recorder, IDialogService dialogs, CellsViewModel cells,
        CanTraceViewModel canTrace, ScheduleViewModel schedule, SettingsViewModel settings, HistoryViewModel history,
        CellAnalysisViewModel cellAnalysis, EnergyViewModel energy, EssRepository repository, SettingsStore store)
    {
        (_loggers, _recorder, _dialogs) = (loggers, recorder, dialogs);
        (Cells, CanTrace, Schedule, Settings, History) = (cells, canTrace, schedule, settings, history);

        (CellAnalysis, Energy, _store) = (cellAnalysis, energy, store);
        _recorder.RetentionDays = settings.RetentionDays;
        _databasePath = repository.DatabasePath;
        ApplyMqtt(settings.Build().Mqtt);

        Schedule.Applied += s =>
        {
            if (_station is not null)
            {
                _station.Schedule = s;
            }
        };
        Settings.Saved += s =>
        {
            _recorder.RetentionDays = s.RetentionDays;
            ApplyMqtt(s.Mqtt);
            if (_station is not null)
            {
                _station.Alarms.Thresholds = s.Thresholds;
                _station.Grid.Options = s.Grid;
                (_station.Limiter.MinSoc, _station.Limiter.MaxSoc) = (s.MinSoc, s.MaxSoc);
            }
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Refresh();
    }

    public CellsViewModel Cells { get; }
    public CanTraceViewModel CanTrace { get; }
    public ScheduleViewModel Schedule { get; }
    public SettingsViewModel Settings { get; }
    public HistoryViewModel History { get; }
    public CellAnalysisViewModel CellAnalysis { get; }
    public EnergyViewModel Energy { get; }

    public ObservableCollection<AlarmRow> ActiveAlarms { get; } = [];
    public ObservableCollection<AlarmRow> AlarmLog { get; } = [];
    public ObservableCollection<OperationRow> OperationLog { get; } = [];

    /// <summary>每秒一个运行数据点，由 View 画到实时曲线上。</summary>
    public event Action<IReadOnlyList<EssSample>>? SamplesArrived;

    public event Action? ChartsResetRequested;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand))]
    private bool _isConnected;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(ResetFaultCommand))]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(IsFault), nameof(IsRunning))]
    private StationState _state;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private bool _isReady;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(ResetFaultCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _bmsOnline;

    [ObservableProperty]
    private bool _pcsOnline;

    /// <summary>本次连接是否接了并网点电表；没接就不显示相关内容。</summary>
    [ObservableProperty]
    private bool _hasMeter;

    [ObservableProperty]
    private bool _meterOnline;

    [ObservableProperty]
    private string _meterText = "—";

    /// <summary>能量流图上的电网节点。没接电表时不知道取电功率，改为显示电网电压。</summary>
    [ObservableProperty]
    private string _gridNodeTitle = "电网";

    [ObservableProperty]
    private string _gridNodeText = "—";

    [ObservableProperty]
    private string _loadText = "—";

    /// <summary>电网到负荷的流向：1 取电，-1 倒送，0 没有功率或不知道。</summary>
    [ObservableProperty]
    private int _gridFlow;

    /// <summary>负荷到储能的流向：1 充电，-1 放电，0 待机或不知道。</summary>
    [ObservableProperty]
    private int _batteryFlow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManual))]
    private bool _isScheduleMode;

    public bool IsManual
    {
        get => !IsScheduleMode;
        set => IsScheduleMode = !value;
    }

    [ObservableProperty]
    private string _powerInput = "0";

    [ObservableProperty]
    private string _message = "点击右上角“连接”开始";

    [ObservableProperty]
    private string _dispatchText = "—";

    [ObservableProperty]
    private string _alarmBanner = "";

    [ObservableProperty]
    private bool _hasCriticalAlarm;

    [ObservableProperty]
    private double _soc;

    [ObservableProperty]
    private string _socText = "—";

    [ObservableProperty]
    private string _powerText = "—";

    [ObservableProperty]
    private string _powerDirection = "";

    [ObservableProperty]
    private string _voltageText = "—";

    [ObservableProperty]
    private string _currentText = "—";

    [ObservableProperty]
    private string _cellText = "—";

    [ObservableProperty]
    private string _spreadText = "—";

    [ObservableProperty]
    private string _temperatureText = "—";

    [ObservableProperty]
    private string _insulationText = "—";

    [ObservableProperty]
    private string _gridText = "—";

    [ObservableProperty]
    private string _energyText = "—";

    [ObservableProperty]
    private string _detailText = "—";

    [ObservableProperty]
    private string _statusBar = "未连接";

    public string StateText => !IsConnected ? "未连接" : State switch
    {
        StationState.Stopped => "已停机",
        StationState.Starting => "启动中",
        StationState.Running => "运行中",
        StationState.Stopping => "停机中",
        _ => "故障锁定",
    };

    public bool IsFault => State == StationState.Fault;
    public bool IsRunning => State == StationState.Running;

    partial void OnStateChanged(StationState value)
    {
        if (value == StationState.Fault)
        {
            Message = _station?.GetView().ShutdownIncomplete == true
                ? "已锁定，但停机没有完成，设备可能仍在运行，请检查现场。通信恢复后会自动补完停机"
                : "已停机并锁定。排除故障后点“故障复位”";
        }
    }

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(StateText));

    partial void OnIsScheduleModeChanged(bool value)
    {
        if (_station is not null)
        {
            _station.Mode = value ? ControlMode.Schedule : ControlMode.Manual;
            Message = value ? "已切换到计划模式" : "已切换到手动模式";
        }
    }

    /// <summary>已得到云平台确认的消息数。</summary>
    public long UplinkSent => _uplink?.Sent ?? 0;

    [RelayCommand]
    private void ToggleTheme()
    {
        Theme.Apply(!Theme.IsDark);
        _store.Save(_store.Load() with { DarkTheme = Theme.IsDark });
    }

    /// <summary>演示模式用：缩短单体电压的记录间隔。</summary>
    public TimeSpan? CellSampleInterval { get; set; }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private void Connect()
    {
        var settings = Settings.Build() with { Schedule = Schedule.Current.Segments };
        if ((settings.Validate() ?? Schedule.Current.Validate()) is { } problem)
        {
            Message = $"设置有误，不能连接：{problem}";
            return;
        }

        EssStation station;
        ICanBus bus;
        try
        {
            station = settings.CreateStation(_loggers, out bus);
            CanTrace.Dbc = settings.DbcFile.Length > 0 ? BmsProtocol.LoadExternal(settings.DbcFile) : BmsProtocol.Dbc;
        }
        catch (Exception ex) when (ex is FormatException or System.IO.IOException or UnauthorizedAccessException)
        {
            Message = ex.Message;
            return;
        }

        station.Mode = IsScheduleMode ? ControlMode.Schedule : ControlMode.Manual;
        station.CellSampleInterval = CellSampleInterval ?? station.CellSampleInterval;
        station.AlarmRaised += a =>
        {
            _recorder.Post(a);
            _uplink?.Post(a);
            _alarmQueue.Enqueue(a);
        };
        station.Operation += o =>
        {
            _recorder.Post(o);
            _operationQueue.Enqueue(o);
        };
        station.SampleProduced += s =>
        {
            _recorder.Post(s);
            _uplink?.Post(s);
            _sampleQueue.Enqueue(s);
        };
        station.CellSampleProduced += _recorder.Post;
        bus.FrameReceived += f => CanTrace.OnFrame(f, "RX");
        bus.FrameSent += f => CanTrace.OnFrame(f, "TX");

        _station = station;
        ChartsResetRequested?.Invoke();
        station.Open();
        IsConnected = true;
        Message = "正在连接设备…";
        _timer.Start();
    }

    private bool CanConnect() => !IsConnected;

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private async Task DisconnectAsync()
    {
        if (State is not (StationState.Stopped or StationState.Fault) && !await LeaveRunningDeviceAsync())
        {
            return;
        }

        await CloseStationAsync();
        Message = "已断开";
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAsync() => RunAsync("启动", s => s.StartAsync());

    private bool CanStart() => IsReady && !IsBusy && State == StationState.Stopped;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private Task StopAsync() => RunAsync("停机", s => s.StopAsync());

    private bool CanStop() => !IsBusy && State == StationState.Running;

    [RelayCommand(CanExecute = nameof(CanReset))]
    private Task ResetFaultAsync() => RunAsync("故障复位", s => s.ResetFaultAsync());

    private bool CanReset() => !IsBusy && State == StationState.Fault;

    [RelayCommand]
    private void ApplyPower()
    {
        if (!double.TryParse(PowerInput, NumberStyles.Float, CultureInfo.InvariantCulture, out var kw) ||
            !(Math.Abs(kw) <= PackLayout.RatedPowerKw)) // 写成取反，输入 NaN 也会被拒绝
        {
            Message = $"功率应为 -{PackLayout.RatedPowerKw} 到 {PackLayout.RatedPowerKw} 之间的数字";
            return;
        }

        if (_station is null)
        {
            Message = "请先连接设备";
            return;
        }

        _station.ManualPowerKw = kw;
        Message = $"功率设定：{Describe(kw)}{(IsRunning ? "" : "（启动后生效）")}";
    }

    /// <summary>关闭窗口时调用；返回 false 表示用户取消。</summary>
    public async Task<bool> TryCloseAsync()
    {
        if (IsConnected && State is not (StationState.Stopped or StationState.Fault) && !await LeaveRunningDeviceAsync())
        {
            return false;
        }

        await ShutdownAsync();
        return true;
    }

    public async Task ShutdownAsync()
    {
        await CloseStationAsync();
        await CanTrace.StopRecordingAsync();
        ApplyMqtt(new MqttOptions());
        await _uplinkClosing;
        await _recorder.DisposeAsync();
    }

    /// <summary>
    /// 按新的选项启停上报。上报和设备连接无关，启动软件就会补传以前没发出去的数据。
    /// 密码从环境变量读取，不写进明文的配置文件。
    /// </summary>
    private void ApplyMqtt(MqttOptions options)
    {
        if (options == _mqttOptions)
        {
            return;
        }

        _mqttOptions = options;
        var (old, closing) = (_uplink, _uplinkClosing);
        _uplink = null;
        _uplinkClosing = SwitchAsync();

        async Task SwitchAsync()
        {
            await closing;
            if (old is not null)
            {
                await old.DisposeAsync();
            }

            if (options.Enabled && options == _mqttOptions)
            {
                var uplink = new MqttUplink(options, new MqttOutbox(_databasePath), _loggers.CreateLogger("MQTT"),
                    Environment.GetEnvironmentVariable("ESSMONITOR_MQTT_PASSWORD"));
                uplink.Start();
                _uplink = uplink;
            }
        }
    }

    private async Task<bool> LeaveRunningDeviceAsync()
    {
        switch (_dialogs.Ask("储能柜正在运行", "建议先停机再断开。直接断开时，PCS 收不到心跳，超过看门狗时限后会自行停机。", "先停机再断开", "直接断开"))
        {
            case null:
                return false;
            case true:
                await RunAsync("停机", s => s.StopAsync());
                return State is StationState.Stopped or StationState.Fault;
            default:
                return true;
        }
    }

    private async Task CloseStationAsync()
    {
        _timer.Stop();
        if (_station is { } station)
        {
            _station = null;
            await station.DisposeAsync();
        }

        (IsConnected, IsReady, BmsOnline, PcsOnline) = (false, false, false, false);
        (HasMeter, MeterOnline, MeterText) = (false, false, "—");
        (GridFlow, BatteryFlow) = (0, 0);
        (State, HasCriticalAlarm, StatusBar) = (StationState.Stopped, false, "未连接");
        ActiveAlarms.Clear();
    }

    private async Task RunAsync(string action, Func<EssStation, Task<string?>> operation)
    {
        if (_station is not { } station)
        {
            return;
        }

        IsBusy = true;
        Message = $"{action}中…";
        try
        {
            var error = await operation(station);
            Message = error is null ? $"{action}成功" : $"{action}失败：{error}";
        }
        catch (OperationCanceledException)
        {
            Message = $"{action}已取消";
        }
        finally
        {
            State = _station?.State ?? StationState.Stopped;
            IsBusy = false;
        }
    }

    private void Refresh()
    {
        if (_station is not { } station)
        {
            return;
        }

        var view = station.GetView();
        (State, BmsOnline, PcsOnline) = (view.State, view.BmsOnline, view.PcsOnline);
        (HasMeter, MeterOnline) = (view.HasMeter, view.Meter is not null);
        IsReady = view is { Bms: not null, Pcs: not null };
        if (IsReady && Message == "正在连接设备…")
        {
            Message = "设备已就绪";
        }

        DispatchText = $"期望 {Describe(view.RequestedKw)}，实际下发 {Describe(view.DispatchedKw)}" +
                       (view.LimitReason is { } reason ? $"\n已限制：{reason}" : "");
        UpdateMeasurements(view);
        UpdateFlow(view);
        DrainQueues(view);

        if (_tick++ % 3 == 0)
        {
            CanTrace.Refresh();
            if (view.Bms is not null)
            {
                Cells.Update(view.Bms);
            }
        }

        var can = view.Can;
        StatusBar = $"CAN 收 {can.Received} 帧状态报文，丢 {can.Lost}，格式错误 {can.ParseErrors}，接收率 {can.ReceiveRate:P2}" +
                    (_uplink is { } u ? $"    MQTT {(u.IsConnected ? "已连接" : "未连接")}，已上报 {u.Sent}，待发 {u.Pending}" : "") +
                    (!view.PcsOnline && view.PcsProblem is { } pcs ? $"    PCS：{pcs}" : "") +
                    (view.HasMeter && view.Meter is null && view.MeterProblem is { } meter ? $"    电表：{meter}" : "") +
                    (_recorder.LastError is { } e ? $"    写库失败：{e}" : "");
    }

    private void UpdateMeasurements(StationView view)
    {
        if (view.Bms is { } b)
        {
            (Soc, SocText) = (b.Soc, $"{b.Soc:0.0} %");
            PowerText = $"{Math.Abs(b.PowerKw):0.0} kW";
            PowerDirection = b.Current > 1 ? "放电" : b.Current < -1 ? "充电" : "待机";
            VoltageText = $"{b.Voltage:0.0} V";
            CurrentText = $"{b.Current:0.0} A";
            CellText = $"{b.MaxCellMv} / {b.MinCellMv} mV";
            SpreadText = $"{b.CellSpreadMv} mV";
            TemperatureText = $"{b.MaxTemperature:0} / {b.MinTemperature:0} °C";
            InsulationText = $"{b.InsulationKohm:0} kΩ";
            DetailText = $"接触器 {(b.ContactorClosed ? "闭合" : "断开")}    SOH {b.Soh:0.0} %\n" +
                         $"允许充电 {b.MaxChargeCurrent:0} A    允许放电 {b.MaxDischargeCurrent:0} A";
        }

        if (view.Pcs is { } p)
        {
            GridText = $"{Format(p.GridVoltage, "0.0")} V    {Format(p.GridFrequency, "0.00")} Hz";
            EnergyText = $"充 {p.ChargedKwh:0.0} / 放 {p.DischargedKwh:0.0} kWh";
        }

        MeterText = view.Meter is not { } m ? "电表离线"
            : $"{(m.PowerKw < 0 ? "倒送" : "取电")} {Math.Abs(m.PowerKw):0.0} kW" + (view.LoadKw is { } load ? $"    负荷 {load:0.0} kW" : "") +
              $"\n累计取电 {Format(m.ImportedKwh, "0.0")} / 倒送 {Format(m.ExportedKwh, "0.0")} kWh";
    }

    /// <summary>能量流图。功率小于 0.5 kW 按没有处理，避免方向来回跳。</summary>
    private void UpdateFlow(StationView view)
    {
        BatteryFlow = view.Bms is { } b ? -Direction(b.PowerKw) : 0;
        GridFlow = view.Meter is { } meter ? Direction(meter.PowerKw) : 0;
        LoadText = view.LoadKw is { } load ? $"{load:0.0} kW" : "—";
        (GridNodeTitle, GridNodeText) = view switch
        {
            { Meter: { } m } => (m.PowerKw < 0 ? "电网 倒送" : "电网 取电", $"{Math.Abs(m.PowerKw):0.0} kW"),
            { HasMeter: true } => ("电网", "电表离线"),
            { Pcs: { } p } => ("电网电压", $"{Format(p.GridVoltage, "0.0")} V"),
            _ => ("电网", "—"),
        };

        static int Direction(double kw) => kw > 0.5 ? 1 : kw < -0.5 ? -1 : 0;
    }

    /// <summary>设备没有提供的测量值是 NaN，显示成 --。</summary>
    private static string Format(double value, string format) => double.IsFinite(value) ? value.ToString(format) : "--";

    private void DrainQueues(StationView view)
    {
        while (_alarmQueue.TryDequeue(out var alarm))
        {
            Insert(AlarmLog, new AlarmRow(alarm));
        }

        while (_operationQueue.TryDequeue(out var operation))
        {
            Insert(OperationLog, new OperationRow(operation));
        }

        var samples = new List<EssSample>();
        while (_sampleQueue.TryDequeue(out var sample))
        {
            samples.Add(sample);
        }

        if (samples.Count > 0)
        {
            SamplesArrived?.Invoke(samples);
        }

        // 先排序再比较：内容没变就不重建列表，否则每次刷新都会闪烁。
        var alarms = view.ActiveAlarms.OrderByDescending(a => a.Level).ToList();
        if (!alarms.SequenceEqual(ActiveAlarms.Select(a => a.Alarm)))
        {
            ActiveAlarms.Clear();
            foreach (var alarm in alarms)
            {
                ActiveAlarms.Add(new AlarmRow(alarm));
            }
        }

        var critical = view.ActiveAlarms.Where(a => a.Level == AlarmLevel.Critical).ToList();
        HasCriticalAlarm = critical.Count > 0;
        AlarmBanner = string.Join("；", critical.Select(a => a.Message));
    }

    private static void Insert<T>(ObservableCollection<T> list, T item)
    {
        list.Insert(0, item);
        if (list.Count > MaxLogRows)
        {
            list.RemoveAt(list.Count - 1);
        }
    }

    private static string Describe(double kw) => kw > 0 ? $"放电 {kw:0.0} kW" : kw < 0 ? $"充电 {-kw:0.0} kW" : "0 kW";
}
