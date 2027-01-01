using System.IO.Ports;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EssMonitor.App.Services;
using EssMonitor.Infrastructure;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Cloud;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Storage;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Meter;
using EssMonitor.Protocol.Pcs;

namespace EssMonitor.App.ViewModels;

/// <summary>一项可编辑的告警阈值。</summary>
public sealed partial class ThresholdRow(string name, string unit, double value, Func<AlarmThresholds, double, AlarmThresholds> set) : ObservableObject
{
    public string Name { get; } = name;
    public string Unit { get; } = unit;

    [ObservableProperty]
    private double _value = value;

    public AlarmThresholds ApplyTo(AlarmThresholds t) => set(t, Value);
}

/// <summary>连接参数、SOC 范围和告警阈值。保存后下次连接生效；阈值、SOC 范围和并网点限值立即生效。</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private const string MapFilter = "寄存器表|*.json|所有文件|*.*";

    private readonly SettingsStore _store;
    private readonly IDialogService _dialogs;

    public SettingsViewModel(SettingsStore store, EssRepository repository, IDialogService dialogs)
    {
        _dialogs = dialogs;
        _store = store;
        SerialPorts = GetSerialPorts();
        DatabasePath = repository.DatabasePath;
        var s = store.Load();
        (_useSerialCan, _canHost, _canPort, _serialPort, _baudRate) = (s.UseSerialCan, s.CanHost, s.CanPort, s.SerialPort, s.BaudRate);
        (_pcsHost, _pcsPort, _pcsUnitId, _minSoc, _maxSoc) = (s.PcsHost, s.PcsPort, s.PcsUnitId, s.MinSoc, s.MaxSoc);
        (_pcsUseSerial, PcsSerial) = (s.PcsUseSerial, new SerialLineEditor(s.PcsSerial, SerialPorts));
        (_dbcFile, _pcsMapFile, _meterMapFile) = (s.DbcFile, s.PcsMapFile, s.Grid.MeterMapFile);
        (_watchdogSeconds, _retentionDays) = (s.WatchdogSeconds, s.RetentionDays);
        var m = s.Mqtt;
        (_mqttEnabled, _mqttHost, _mqttPort, _mqttUseTls) = (m.Enabled, m.Host, m.Port, m.UseTls);
        (_mqttUserName, _mqttStationId, _mqttInterval) = (m.UserName, m.StationId, m.IntervalSeconds);

        var g = s.Grid;
        (_meterEnabled, _meterHost, _meterPort, _meterUnitId) = (g.Enabled, g.MeterHost, g.MeterPort, g.MeterUnitId);
        (_meterUseSerial, MeterSerial) = (g.MeterUseSerial, new SerialLineEditor(g.MeterSerial, SerialPorts));
        (_preventExport, _demandLimitKw, _gridMarginKw) = (g.PreventExport, g.DemandLimitKw, g.MarginKw);

        var t = s.Thresholds;
        Thresholds =
        [
            new("单体过压 一级", "mV", t.CellHighWarningMv, (x, v) => x with { CellHighWarningMv = v }),
            new("单体过压 二级", "mV", t.CellHighCriticalMv, (x, v) => x with { CellHighCriticalMv = v }),
            new("单体欠压 一级", "mV", t.CellLowWarningMv, (x, v) => x with { CellLowWarningMv = v }),
            new("单体欠压 二级", "mV", t.CellLowCriticalMv, (x, v) => x with { CellLowCriticalMv = v }),
            new("单体压差 一级", "mV", t.CellSpreadWarningMv, (x, v) => x with { CellSpreadWarningMv = v }),
            new("单体压差 二级", "mV", t.CellSpreadCriticalMv, (x, v) => x with { CellSpreadCriticalMv = v }),
            new("高温 一级", "°C", t.TemperatureHighWarning, (x, v) => x with { TemperatureHighWarning = v }),
            new("高温 二级", "°C", t.TemperatureHighCritical, (x, v) => x with { TemperatureHighCritical = v }),
            new("低温 一级", "°C", t.TemperatureLowWarning, (x, v) => x with { TemperatureLowWarning = v }),
            new("温差 一级", "°C", t.TemperatureSpreadWarning, (x, v) => x with { TemperatureSpreadWarning = v }),
            new("SOC 偏低 一级", "%", t.SocLowWarning, (x, v) => x with { SocLowWarning = v }),
            new("绝缘 一级", "kΩ", t.InsulationWarningKohm, (x, v) => x with { InsulationWarningKohm = v }),
            new("绝缘 二级", "kΩ", t.InsulationCriticalKohm, (x, v) => x with { InsulationCriticalKohm = v }),
            new("过流 二级", "A", t.CurrentCritical, (x, v) => x with { CurrentCritical = v }),
        ];
    }

    public event Action<StationSettings>? Saved;

    public string DatabasePath { get; }

    public IReadOnlyList<ThresholdRow> Thresholds { get; }

    public string[] SerialPorts { get; }

    public SerialLineEditor PcsSerial { get; }

    public SerialLineEditor MeterSerial { get; }

    public bool UseTcpCan
    {
        get => !UseSerialCan;
        set => UseSerialCan = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseTcpCan))]
    private bool _useSerialCan;

    [ObservableProperty]
    private string _canHost;

    [ObservableProperty]
    private int _canPort;

    [ObservableProperty]
    private string _serialPort;

    [ObservableProperty]
    private int _baudRate;

    public bool UsePcsTcp
    {
        get => !PcsUseSerial;
        set => PcsUseSerial = !value;
    }

    /// <summary>走 RS485 串口（Modbus RTU）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsePcsTcp))]
    private bool _pcsUseSerial;

    [ObservableProperty]
    private string _pcsHost;

    [ObservableProperty]
    private int _pcsPort;

    [ObservableProperty]
    private byte _pcsUnitId;

    /// <summary>外部 DBC，空为内置。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DbcText))]
    private string _dbcFile;

    public string DbcText => DbcFile.Length == 0 ? "内置 bms.dbc" : DbcFile;

    /// <summary>外部 PCS 寄存器表，空为内置。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PcsMapText))]
    private string _pcsMapFile;

    public string PcsMapText => PcsMapFile.Length == 0 ? "内置" : PcsMapFile;

    /// <summary>外部电表寄存器表，空为内置。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MeterMapText))]
    private string _meterMapFile;

    public string MeterMapText => MeterMapFile.Length == 0 ? "内置" : MeterMapFile;

    [ObservableProperty]
    private int _watchdogSeconds;

    [ObservableProperty]
    private int _retentionDays;

    [ObservableProperty]
    private bool _meterEnabled;

    public bool UseMeterTcp
    {
        get => !MeterUseSerial;
        set => MeterUseSerial = !value;
    }

    /// <summary>走 RS485 串口（Modbus RTU）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseMeterTcp))]
    private bool _meterUseSerial;

    [ObservableProperty]
    private string _meterHost;

    [ObservableProperty]
    private int _meterPort;

    [ObservableProperty]
    private byte _meterUnitId;

    [ObservableProperty]
    private bool _preventExport;

    [ObservableProperty]
    private double _demandLimitKw;

    [ObservableProperty]
    private double _gridMarginKw;

    [ObservableProperty]
    private bool _mqttEnabled;

    [ObservableProperty]
    private string _mqttHost;

    [ObservableProperty]
    private int _mqttPort;

    [ObservableProperty]
    private bool _mqttUseTls;

    [ObservableProperty]
    private string _mqttUserName;

    [ObservableProperty]
    private string _mqttStationId;

    [ObservableProperty]
    private int _mqttInterval;

    [ObservableProperty]
    private double _minSoc;

    [ObservableProperty]
    private double _maxSoc;

    [ObservableProperty]
    private string _message = "";

    [ObservableProperty]
    private bool _hasError;

    public StationSettings Build() => _store.Load() with
    {
        UseSerialCan = UseSerialCan, CanHost = CanHost.Trim(), CanPort = CanPort, SerialPort = SerialPort, BaudRate = BaudRate,
        PcsHost = PcsHost.Trim(), PcsPort = PcsPort, PcsUnitId = PcsUnitId,
        PcsUseSerial = PcsUseSerial, PcsSerial = PcsSerial.Build(), MinSoc = MinSoc, MaxSoc = MaxSoc,
        DbcFile = DbcFile, PcsMapFile = PcsMapFile, WatchdogSeconds = WatchdogSeconds, RetentionDays = RetentionDays,
        Grid = new GridOptions
        {
            Enabled = MeterEnabled, MeterHost = MeterHost.Trim(), MeterPort = MeterPort, MeterUnitId = MeterUnitId,
            MeterUseSerial = MeterUseSerial, MeterSerial = MeterSerial.Build(), MeterMapFile = MeterMapFile,
            PreventExport = PreventExport, DemandLimitKw = DemandLimitKw, MarginKw = GridMarginKw,
        },
        Mqtt = new MqttOptions
        {
            Enabled = MqttEnabled, Host = MqttHost.Trim(), Port = MqttPort, UseTls = MqttUseTls,
            UserName = MqttUserName.Trim(), StationId = MqttStationId.Trim(), IntervalSeconds = MqttInterval,
        },
        Thresholds = Thresholds.Aggregate(new AlarmThresholds(), (t, row) => row.ApplyTo(t)),
    };

    [RelayCommand]
    private void BrowseDbc() => Browse("DBC", "DBC 文件|*.dbc|所有文件|*.*", path =>
    {
        BmsProtocol.LoadExternal(path);
        DbcFile = path;
        return "";
    });

    [RelayCommand]
    private void BrowsePcsMap() => Browse("PCS 寄存器表", MapFilter, path =>
    {
        var map = PcsRegisterMap.Load(path);
        PcsMapFile = path;
        return map.HasWatchdog ? "" : "。注意：没有心跳，上位机断开后 PCS 不会自行停机";
    });

    [RelayCommand]
    private void BrowseMeterMap() => Browse("电表寄存器表", MapFilter, path =>
    {
        MeterRegisterMap.Load(path);
        MeterMapFile = path;
        return "";
    });

    /// <summary>选中时就检查，不等到连接设备才发现有问题。</summary>
    /// <param name="use">检查并采用这个文件，返回附加提示。</param>
    private void Browse(string what, string filter, Func<string, string> use)
    {
        if (_dialogs.OpenFile(filter) is not { } path)
        {
            return;
        }

        try
        {
            var note = use(path);
            (Message, HasError) = ($"{what}检查通过，保存后下次连接生效{note}", false);
        }
        catch (Exception ex) when (ex is FormatException or System.IO.IOException or UnauthorizedAccessException)
        {
            (Message, HasError) = ($"{what}不可用：{ex.Message}", true);
        }
    }

    [RelayCommand]
    private void ResetDbc() => DbcFile = "";

    [RelayCommand]
    private void ResetPcsMap() => PcsMapFile = "";

    [RelayCommand]
    private void ResetMeterMap() => MeterMapFile = "";

    [RelayCommand]
    private void Save()
    {
        var settings = Build();
        if (settings.Validate() is { } problem)
        {
            (Message, HasError) = (problem, true);
            return;
        }

        _store.Save(settings);
        Saved?.Invoke(settings);
        (Message, HasError) = ($"已保存（{DateTime.Now:HH:mm:ss}）。阈值、SOC 范围和并网点限值立即生效，连接参数下次连接生效", false);
    }

    private static string[] GetSerialPorts()
    {
        try
        {
            return System.IO.Ports.SerialPort.GetPortNames();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            return [];
        }
    }
}
