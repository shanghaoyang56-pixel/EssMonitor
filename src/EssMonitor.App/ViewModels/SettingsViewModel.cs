using System.IO.Ports;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EssMonitor.App.Services;
using EssMonitor.Infrastructure;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Cloud;
using EssMonitor.Infrastructure.Storage;
using EssMonitor.Protocol.Bms;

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

/// <summary>连接参数、SOC 范围和告警阈值。保存后下次连接生效；阈值和 SOC 范围立即生效。</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly IDialogService _dialogs;

    public SettingsViewModel(SettingsStore store, EssRepository repository, IDialogService dialogs)
    {
        _dialogs = dialogs;
        _store = store;
        DatabasePath = repository.DatabasePath;
        var s = store.Load();
        (_useSerialCan, _canHost, _canPort, _serialPort, _baudRate) = (s.UseSerialCan, s.CanHost, s.CanPort, s.SerialPort, s.BaudRate);
        (_pcsHost, _pcsPort, _pcsUnitId, _minSoc, _maxSoc) = (s.PcsHost, s.PcsPort, s.PcsUnitId, s.MinSoc, s.MaxSoc);
        (_dbcFile, _watchdogSeconds, _retentionDays) = (s.DbcFile, s.WatchdogSeconds, s.RetentionDays);
        var m = s.Mqtt;
        (_mqttEnabled, _mqttHost, _mqttPort, _mqttUseTls) = (m.Enabled, m.Host, m.Port, m.UseTls);
        (_mqttUserName, _mqttStationId, _mqttInterval) = (m.UserName, m.StationId, m.IntervalSeconds);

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

    public string[] SerialPorts { get; } = GetSerialPorts();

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

    [ObservableProperty]
    private int _watchdogSeconds;

    [ObservableProperty]
    private int _retentionDays;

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
        PcsHost = PcsHost.Trim(), PcsPort = PcsPort, PcsUnitId = PcsUnitId, MinSoc = MinSoc, MaxSoc = MaxSoc,
        DbcFile = DbcFile, WatchdogSeconds = WatchdogSeconds, RetentionDays = RetentionDays,
        Mqtt = new MqttOptions
        {
            Enabled = MqttEnabled, Host = MqttHost.Trim(), Port = MqttPort, UseTls = MqttUseTls,
            UserName = MqttUserName.Trim(), StationId = MqttStationId.Trim(), IntervalSeconds = MqttInterval,
        },
        Thresholds = Thresholds.Aggregate(new AlarmThresholds(), (t, row) => row.ApplyTo(t)),
    };

    [RelayCommand]
    private void BrowseDbc()
    {
        if (_dialogs.OpenFile("DBC 文件|*.dbc|所有文件|*.*") is not { } path)
        {
            return;
        }

        try
        {
            BmsProtocol.LoadExternal(path); // 选中时就检查，不等到连接设备才发现缺信号
            DbcFile = path;
            (Message, HasError) = ("DBC 检查通过，保存后下次连接生效", false);
        }
        catch (Exception ex) when (ex is FormatException or System.IO.IOException or UnauthorizedAccessException)
        {
            (Message, HasError) = ($"DBC 不可用：{ex.Message}", true);
        }
    }

    [RelayCommand]
    private void ResetDbc() => DbcFile = "";

    [RelayCommand]
    private void Save()
    {
        var settings = Build();
        if (Validate(settings) is { } problem)
        {
            (Message, HasError) = (problem, true);
            return;
        }

        _store.Save(settings);
        Saved?.Invoke(settings);
        (Message, HasError) = ($"已保存（{DateTime.Now:HH:mm:ss}）。阈值和 SOC 范围立即生效，连接参数下次连接生效", false);
    }

    private static string? Validate(StationSettings s)
    {
        var t = s.Thresholds;
        return s.WatchdogSeconds is < 0 or > 600 ? "看门狗时限应在 0–600 秒之间"
            : s.Mqtt.StationId.Length == 0 || s.Mqtt.StationId.IndexOfAny(['/', '+', '#', ' ']) >= 0 ? "MQTT 站号不能为空，也不能包含 / + # 和空格"
            : s.Mqtt.Port is < 1 or > 65535 || s.Mqtt.IntervalSeconds < 1 ? "MQTT 端口或上报间隔不正确"
            : s.RetentionDays < 0 ? "保留天数不能为负"
            : s.MinSoc is < 0 or > 100 || s.MaxSoc is < 0 or > 100 || s.MinSoc + 5 > s.MaxSoc ? "SOC 上限至少要比下限高 5%，且都在 0–100 之间"
            : t.CellHighWarningMv > t.CellHighCriticalMv || t.CellSpreadWarningMv > t.CellSpreadCriticalMv ||
              t.TemperatureHighWarning > t.TemperatureHighCritical ? "过压、压差、高温的一级阈值不能高于二级"
            : t.CellLowWarningMv < t.CellLowCriticalMv || t.InsulationWarningKohm < t.InsulationCriticalKohm ? "欠压、绝缘的一级阈值不能低于二级"
            : null;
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
