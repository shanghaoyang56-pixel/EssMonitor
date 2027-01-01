using System.Net;
using System.Net.Sockets;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Can;
using EssMonitor.Protocol.Meter;
using EssMonitor.Protocol.Modbus;
using EssMonitor.Protocol.Pcs;
using NModbus;
using NModbus.Data;
using NModbus.IO;

namespace EssMonitor.Simulator;

public sealed record SimulatorOptions
{
    /// <summary>CAN（SLCAN over TCP）监听端口；0 表示自动分配。</summary>
    public int CanPort { get; init; } = 9200;

    /// <summary>填写后 CAN 改走串口，不再监听 TCP。</summary>
    public string? SerialPort { get; init; }

    public int BaudRate { get; init; } = 115200;

    public int ModbusPort { get; init; } = 5020;

    /// <summary>并网点电表的 Modbus TCP 端口。</summary>
    public int MeterPort { get; init; } = 5021;

    /// <summary>打开 RS485 总线；填写后 PCS 和电表同时也挂在这条总线上（Modbus RTU），网口照常可用。</summary>
    public Func<IStreamResource>? OpenRs485 { get; init; }

    /// <summary>厂区负荷。</summary>
    public double LoadKw { get; init; } = 120;

    /// <summary>内置 MQTT 服务器端口，不填则不启动。</summary>
    public int? MqttPort { get; init; }

    public double InitialSoc { get; init; } = 60;

    /// <summary>SOC 和电量累计的加速倍数。</summary>
    public double Speed { get; init; } = 1;

    public double CorruptRate { get; init; }

    /// <summary>BMS 使用的 DBC，默认用内置的。</summary>
    public DbcDatabase Dbc { get; init; } = BmsProtocol.Dbc;

    public PcsRegisterMap PcsMap { get; init; } = PcsRegisterMap.BuiltIn;

    public MeterRegisterMap MeterMap { get; init; } = MeterRegisterMap.BuiltIn;

    public FaultScenario Fault { get; init; }

    /// <summary>启动多少秒后触发故障。</summary>
    public double FaultAfterSeconds { get; init; } = 20;
}

/// <summary>把物理模型、BMS（CAN）、PCS 和并网点电表（Modbus TCP）组装起来。命令行程序和集成测试共用。</summary>
public sealed class SimulatorHost : IAsyncDisposable
{
    /// <summary>电表在 RS485 总线上的从站地址；PCS 用 1，同一条总线上不能重复。</summary>
    public const byte Rs485MeterUnitId = 2;

    private readonly SlaveDataStore _pcsData = new();
    private readonly SlaveDataStore _meterData = new();
    private IStreamResource? _rs485;
    private readonly SimulatorOptions _options;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly TcpListener? _canListener;
    private readonly TcpListener _modbusListener;
    private readonly TcpListener _meterListener;
    private readonly List<Task> _tasks = [];

    public SimulatorHost(SimulatorOptions options, Action<string>? log = null)
    {
        _options = options;
        _log = log ?? (_ => { });
        Plant = new BatteryPlant(options.InitialSoc);
        _canListener = options.SerialPort is null ? new TcpListener(IPAddress.Any, options.CanPort) : null;
        _modbusListener = new TcpListener(IPAddress.Any, options.ModbusPort);
        _meterListener = new TcpListener(IPAddress.Any, options.MeterPort);
        Site = new GridSite(options.LoadKw);
    }

    public BatteryPlant Plant { get; }

    public GridSite Site { get; }

    public int CanPort => ((IPEndPoint)_canListener!.LocalEndpoint).Port;

    public int ModbusPort => ((IPEndPoint)_modbusListener.LocalEndpoint).Port;

    public int MeterPort => ((IPEndPoint)_meterListener.LocalEndpoint).Port;

    public Task<Task> Completion => Task.WhenAny(_tasks);

    public void Start()
    {
        var can = new BmsCanServer(Plant, _log, _options.CorruptRate, _options.Dbc);
        if (_canListener is not null)
        {
            _canListener.Start();
            _tasks.Add(can.RunTcpAsync(_canListener, _cts.Token));
            _log($"BMS：SLCAN over TCP，端口 {CanPort}");
        }
        else
        {
            _tasks.Add(can.RunSerialAsync(_options.SerialPort!, _options.BaudRate, _cts.Token));
        }

        _modbusListener.Start();
        _log($"PCS：Modbus TCP，端口 {ModbusPort}，从站地址 {PcsRegisterMap.UnitId}，寄存器表：{_options.PcsMap.Name}");
        _meterListener.Start();
        _log($"并网点电表：Modbus TCP，端口 {MeterPort}，从站地址 {MeterRegisterMap.UnitId}，负荷 {_options.LoadKw} kW，寄存器表：{_options.MeterMap.Name}");
        _tasks.Add(PlantLoopAsync(_cts.Token));
        _tasks.Add(MeterLoopAsync(_cts.Token));
        _tasks.Add(ModbusLoopAsync(_cts.Token));
        if (_options.OpenRs485 is not null)
        {
            _rs485 = _options.OpenRs485();
            _tasks.Add(Task.Factory.StartNew(() => ServeRs485(_rs485), TaskCreationOptions.LongRunning));
            _log($"RS485：Modbus RTU，PCS 从站地址 {PcsRegisterMap.UnitId}，电表从站地址 {Rs485MeterUnitId}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _canListener?.Stop();
        _modbusListener.Stop();
        _meterListener.Stop();
        try
        {
            await Task.WhenAll(_tasks);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException)
        {
            // 停止时的正常中断
        }

        _rs485?.Dispose();
        _cts.Dispose();
    }

    /// <summary>和网口的从站共用同一份寄存器，所以走哪条路读写结果都一样。</summary>
    private void ServeRs485(IStreamResource port)
    {
        var factory = new ModbusFactory();
        port.ReadTimeout = 100; // 总线空闲时定期醒来检查是否该退出
        port.WriteTimeout = 1000;
        var network = factory.CreateSlaveNetwork(factory.CreateRtuTransport(port));
        network.AddSlave(factory.CreateSlave(PcsRegisterMap.UnitId, _pcsData));
        network.AddSlave(factory.CreateSlave(Rs485MeterUnitId, _meterData));
        network.ListenAsync(_cts.Token).GetAwaiter().GetResult(); // NModbus 的串口监听是同步的，一直运行到取消
    }

    private async Task PlantLoopAsync(CancellationToken ct)
    {
        const double step = 0.05;
        var elapsed = 0.0;
        var faultPending = _options.Fault != FaultScenario.None;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(step));
        while (await timer.WaitForNextTickAsync(ct))
        {
            Plant.Step(step, _options.Speed);
            Site.Step(step, _options.Speed, Plant.GetPcs().ActivePowerKw);
            elapsed += step;
            if (faultPending && elapsed >= _options.FaultAfterSeconds)
            {
                faultPending = false;
                _log($"注入故障：{_options.Fault}");
                if (_options.Fault == FaultScenario.LoadDrop)
                {
                    Site.LoadKw *= 0.2;
                }
                else
                {
                    Plant.Inject(_options.Fault);
                }
            }
        }
    }

    /// <summary>并网点电表：100 ms 刷新一次读数。</summary>
    private async Task MeterLoopAsync(CancellationToken ct)
    {
        var factory = new ModbusFactory();
        using var network = factory.CreateSlaveNetwork(_meterListener);
        var slave = factory.CreateSlave(MeterRegisterMap.UnitId, _meterData);
        network.AddSlave(slave);
        var map = _options.MeterMap;
        Publish(slave, map, map.Encode(Site.GetMeter()));
        _ = network.ListenAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // 原因见 ModbusLoopAsync

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(ct))
        {
            Publish(slave, map, map.Encode(Site.GetMeter()));
        }
    }

    private static void Publish(IModbusSlave slave, RegisterMap map, IEnumerable<(ushort Address, ushort[] Values)> points)
    {
        var registers = map.ReadFunction == 4 ? slave.DataStore.InputRegisters : slave.DataStore.HoldingRegisters;
        foreach (var (address, values) in points)
        {
            registers.WritePoints(address, values);
        }
    }

    /// <summary>Modbus 从站：100 ms 刷新测量区，并执行控制区里的指令。</summary>
    private async Task ModbusLoopAsync(CancellationToken ct)
    {
        var factory = new ModbusFactory();
        using var network = factory.CreateSlaveNetwork(_modbusListener);
        var slave = factory.CreateSlave(PcsRegisterMap.UnitId, _pcsData);
        network.AddSlave(slave);
        var registers = slave.DataStore.HoldingRegisters;

        // 不把 ct 传给 ListenAsync：它的取消回调会去访问监听器，和 network.Dispose 同时发生时抛 ObjectDisposedException。
        // 退出时由 network.Dispose 和 DisposeAsync 里的 Stop 结束监听；停止监听时会抛异常，忽略。
        _ = network.ListenAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);

        var map = _options.PcsMap;
        var running = false;
        double? lastHeartbeat = null;
        var heartbeatAt = Environment.TickCount64;

        // 读一个控制点；寄存器表没有这一项时返回 null。
        double? Control(string name)
        {
            if (!map.Points.TryGetValue(name, out var point))
            {
                return null;
            }

            var values = registers.ReadPoints(point.Address, (ushort)point.Length);
            return point.Decode(values.Select((v, n) => (Key: point.Address + n, v)).ToDictionary(x => x.Key, x => x.v));
        }

        void SetControl(string name, double value) => registers.WritePoints(map.Points[name].Address, map.Points[name].Encode(value));

        SetControl(PcsRegisterMap.RunCommand, map.StopValue);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (Control(PcsRegisterMap.FaultReset) == map.ResetValue)
            {
                Plant.ResetPcsFault();
                SetControl(PcsRegisterMap.FaultReset, 0);
                _log("PCS 故障复位");
            }

            var run = Control(PcsRegisterMap.RunCommand) == map.StartValue;
            if (run != running)
            {
                running = run;
                Plant.SetPcs(running);
                _log(running ? "PCS 启动" : "PCS 停机");
            }

            var (heartbeat, timeout) = (Control(PcsRegisterMap.Heartbeat), Control(PcsRegisterMap.WatchdogTimeout));
            if (heartbeat != lastHeartbeat || !running)
            {
                lastHeartbeat = heartbeat;
                heartbeatAt = Environment.TickCount64;
            }
            else if (timeout > 0 && Environment.TickCount64 - heartbeatAt > timeout * 1000)
            {
                running = false;
                SetControl(PcsRegisterMap.RunCommand, map.StopValue);
                Plant.TripWatchdog();
                _log($"看门狗超时：{timeout} 秒没有收到上位机心跳，PCS 自行停机");
            }

            Plant.SetPower(Control(PcsRegisterMap.PowerSetpoint)!.Value);
            Publish(slave, map, map.EncodeMeasurements(Plant.GetPcs()));
        }
    }
}
