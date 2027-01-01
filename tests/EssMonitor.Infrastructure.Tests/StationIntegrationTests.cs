using System.Collections.Concurrent;
using EssMonitor.Core;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Can;
using EssMonitor.Protocol.Pcs;
using EssMonitor.Simulator;
using Microsoft.Extensions.Logging.Abstractions;

namespace EssMonitor.Infrastructure.Tests;

/// <summary>端到端测试：真实的上位机控制代码，通过真实的 TCP 连接，对接模拟储能柜。</summary>
public sealed class StationIntegrationTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<AlarmEvent> _alarms = new();
    private readonly ConcurrentQueue<OperationLog> _operations = new();
    private readonly ConcurrentQueue<EssSample> _samples = new();
    private SimulatorHost? _simulator;
    private readonly ConcurrentQueue<CellSample> _cellSamples = new();
    private EssStation? _station;
    private ICanBus? _bus;
    private StationSettings _settings = new();

    private EssStation Station => _station!;
    private BatteryPlant Plant => _simulator!.Plant;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_station is not null)
        {
            await _station.DisposeAsync();
        }

        if (_simulator is not null)
        {
            await _simulator.DisposeAsync();
        }
    }

    private async Task ConnectAsync(SimulatorOptions? options = null, StationSettings? settings = null)
    {
        _settings = settings ?? new StationSettings();
        _simulator = new SimulatorHost((options ?? new SimulatorOptions()) with { CanPort = 0, ModbusPort = 0, MeterPort = 0 });
        _simulator.Start();
        _station = CreateStation(_simulator.CanPort, _simulator.ModbusPort);
        await WaitAsync(() => Station.GetView() is { Bms: not null, Pcs: not null }, "上线");
    }

    private EssStation CreateStation(int canPort, int modbusPort)
    {
        var station = (_settings with { CanPort = canPort, PcsPort = modbusPort }).CreateStation(NullLoggerFactory.Instance, out _bus);
        station.AlarmRaised += _alarms.Enqueue;
        station.Operation += _operations.Enqueue;
        station.SampleProduced += _samples.Enqueue;
        station.CellSampleProduced += _cellSamples.Enqueue;
        station.Open();
        return station;
    }

    private static async Task WaitAsync(Func<bool> condition, string what, int seconds = 15)
    {
        var deadline = Environment.TickCount64 + seconds * 1000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, $"等待超时：{what}");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task ReadsCompleteBatteryData()
    {
        await ConnectAsync();
        await WaitAsync(() => Station.GetView().Bms!.CellsMv.All(c => c > 0), "全部电芯电压");

        var bms = Station.GetView().Bms!;
        Assert.Equal(PackLayout.CellCount, bms.CellsMv.Count);
        Assert.Equal(bms.CellsMv.Sum(c => c) / 1000.0, bms.Voltage, 0); // 总压 ≈ 单体之和
        Assert.All(bms.Temperatures, t => Assert.InRange(t, 15, 40));
        await WaitAsync(() => _samples.Count >= 2, "每秒采样");
        Assert.Empty(_alarms);
    }

    [Fact]
    public async Task FullCycle_StartDischargeChargeStop()
    {
        await ConnectAsync();
        Assert.Null(await Station.StartAsync());
        Assert.Equal(StationState.Running, Station.State);

        Station.ManualPowerKw = 80;
        await WaitAsync(() => Station.GetView().Pcs!.ActivePowerKw is > 75 and < 82, "放电 80 kW");
        Assert.True(Station.GetView().Bms!.Current > 90);

        Station.ManualPowerKw = -50;
        await WaitAsync(() => Station.GetView().Bms!.PowerKw is > -52 and < -48, "充电 50 kW");

        Assert.Null(await Station.StopAsync());
        Assert.Equal(StationState.Stopped, Station.State);
        Assert.False(Plant.GetBms().ContactorClosed);
        Assert.Equal(PcsRunState.Stopped, Plant.GetPcs().RunState);
        Assert.Empty(_alarms);
    }

    [Fact]
    public async Task ContactorIsNeverOpenedUnderLoad()
    {
        await ConnectAsync();
        await Station.StartAsync();
        Station.ManualPowerKw = 100;
        await WaitAsync(() => Plant.GetBms().Current > 110, "满功率");

        var stop = Station.StopAsync();
        double currentWhenOpened = double.NaN, last = double.NaN;
        while (!stop.IsCompleted)
        {
            var bms = Plant.GetBms();
            if (!bms.ContactorClosed)
            {
                currentWhenOpened = last;
                break;
            }

            last = Math.Abs(bms.Current);
            await Task.Delay(5);
        }

        await stop;
        Assert.True(currentWhenOpened < 5, $"分闸前电流 {currentWhenOpened} A");
    }

    [Fact]
    public async Task CellOverVoltageTriggersProtectionAndLocksUntilReset()
    {
        await ConnectAsync();
        await Station.StartAsync();
        Station.ManualPowerKw = -80;
        await WaitAsync(() => Plant.GetBms().Current < -90, "充电");

        Plant.Inject(FaultScenario.CellOverVoltage);
        await WaitAsync(() => Station.State == StationState.Fault, "保护停机", 25);

        Assert.Contains(_alarms, a => a is { Code: "CELL_OV_2", Level: AlarmLevel.Critical });
        Assert.Contains("2#包 第 30 节", _alarms.First(a => a.Code == "CELL_OV_2").Message);
        Assert.False(Plant.GetBms().ContactorClosed);
        Assert.Contains("锁定", await Station.StartAsync());

        Assert.Null(await Station.ResetFaultAsync());
        Assert.Null(await Station.StartAsync());
    }

    [Fact]
    public async Task BmsSilenceStopsPcsEvenThoughTheConnectionIsAlive()
    {
        await ConnectAsync();
        await Station.StartAsync();
        Station.ManualPowerKw = 60;
        await WaitAsync(() => Plant.GetBms().Current > 70, "放电");

        Plant.Inject(FaultScenario.BmsSilent);
        await WaitAsync(() => Plant.GetPcs().RunState == PcsRunState.Stopped, "PCS 停机");
        await WaitAsync(() => Station.State == StationState.Fault, "故障锁定", 25);
        Assert.Contains(_alarms, a => a.Code == "BMS_OFFLINE");

        Plant.Inject(FaultScenario.None);
        await WaitAsync(() => Station.GetView().Bms is not null, "BMS 恢复");
        await WaitAsync(() => !Plant.GetBms().ContactorClosed, "离线期间没能分的闸，恢复后补上");
        Assert.Null(await Station.ResetFaultAsync());
    }

    [Fact]
    public async Task PcsFaultIsDetectedAndCanBeReset()
    {
        await ConnectAsync();
        await Station.StartAsync();
        Plant.Inject(FaultScenario.PcsFault);

        await WaitAsync(() => Station.State == StationState.Fault, "故障锁定", 25);
        Assert.Contains(_alarms, a => a.Code == "PCS_FAULT" && a.Message.Contains("0x21"));
        Assert.Null(await Station.ResetFaultAsync());
        Assert.Equal(StationState.Stopped, Station.State);
    }

    [Fact]
    public async Task ActiveCriticalAlarmBlocksStart()
    {
        await ConnectAsync();
        Plant.Inject(FaultScenario.Insulation);
        await WaitAsync(() => _alarms.Any(a => a.Code == "INSULATION_2"), "绝缘告警");

        Assert.Contains("二级告警", await Station.StartAsync());
        Assert.False(Plant.GetBms().ContactorClosed);
    }

    [Fact]
    public async Task DischargeStopsAtSocLimit()
    {
        await ConnectAsync(new SimulatorOptions { InitialSoc = 11, Speed = 100 });
        await Station.StartAsync();
        Station.ManualPowerKw = 100;

        await WaitAsync(() => Station.GetView() is { Bms.Soc: <= 10, DispatchedKw: 0 }, "SOC 到下限停止放电");
        Assert.Contains("下限", Station.GetView().LimitReason);
        Assert.Equal(StationState.Running, Station.State); // 只限功率，不停机
    }

    [Fact]
    public async Task ScheduleModeFollowsThePlan()
    {
        await ConnectAsync();
        Station.Schedule = new PowerSchedule([new ScheduleSegment(TimeSpan.Zero, TimeSpan.FromDays(1), -42)]);
        Station.Mode = ControlMode.Schedule;
        Station.ManualPowerKw = 90; // 计划模式下手动值不生效
        await Station.StartAsync();

        await WaitAsync(() => Station.GetView().Bms!.PowerKw is > -43 and < -41, "按计划充电");
    }

    [Fact]
    public async Task RestartedHostTakesOverWithoutInterruptingPower()
    {
        await ConnectAsync();
        await Station.StartAsync();
        Station.ManualPowerKw = 55;
        await WaitAsync(() => Plant.GetPcs().PowerSetpointKw == 55, "功率设定");

        await Station.DisposeAsync(); // 上位机退出，设备继续运行
        _station = CreateStation(_simulator!.CanPort, _simulator.ModbusPort);

        await WaitAsync(() => Station.State == StationState.Running, "接管");
        await Task.Delay(1000);
        Assert.Equal(55, Plant.GetPcs().PowerSetpointKw);
        Assert.Contains(_operations, o => o.Action == "接管");
    }

    [Fact]
    public async Task PcsStopsItselfWhenHostDisappears()
    {
        await ConnectAsync(settings: new StationSettings { WatchdogSeconds = 2 });
        await Station.StartAsync();
        Station.ManualPowerKw = 70;
        await WaitAsync(() => Plant.GetBms().Current > 80, "放电");
        await Task.Delay(3000);
        Assert.Equal(PcsRunState.Running, Plant.GetPcs().RunState); // 心跳正常时不会误动作

        await Station.DisposeAsync(); // 相当于上位机崩溃：没有停机就消失了
        await WaitAsync(() => Plant.GetPcs() is { RunState: PcsRunState.Stopped, FaultCode: PcsRegisterMap.WatchdogFaultCode }, "看门狗停机");
        await WaitAsync(() => Math.Abs(Plant.GetBms().Current) < 1, "电流归零");

        // 上位机恢复后不接管已停机的设备，可以重新启动。
        _station = CreateStation(_simulator!.CanPort, _simulator.ModbusPort);
        await WaitAsync(() => Station.GetView() is { Bms: not null, Pcs: not null }, "上线");
        Assert.Equal(StationState.Stopped, Station.State);
        Assert.Null(await Station.StartAsync());
        Assert.Equal(0u, Plant.GetPcs().FaultCode);
    }

    [Fact]
    public async Task UnexpectedPcsStopIsTreatedAsFault()
    {
        await ConnectAsync();
        await Station.StartAsync();
        Plant.SetPcs(false); // 有人在 PCS 面板上按了停机

        await WaitAsync(() => Station.State == StationState.Fault, "故障锁定", 25);
        Assert.Contains(_alarms, a => a.Code == "PCS_STOPPED" && a.Message.Contains("意外停机"));
        Assert.False(Plant.GetBms().ContactorClosed);
        Assert.Null(await Station.ResetFaultAsync());
    }

    [Fact]
    public async Task WorksWithExternalDbcUsingDifferentLayout()
    {
        // 模拟换了一家 BMS：报文 ID、字节序和系数都不同，只换 DBC 文件，不改代码。
        var path = Path.Combine(Path.GetTempPath(), $"vendor-{Guid.NewGuid():N}.dbc");
        var id = 0x1805_F401u | 0x8000_0000;
        await File.WriteAllTextAsync(path, VendorDbc(id));
        try
        {
            var dbc = BmsProtocol.LoadExternal(path);
            Assert.NotEqual(BmsProtocol.Dbc["BMS_Status"].Id, dbc["BMS_Status"].Id);
            await ConnectAsync(new SimulatorOptions { Dbc = dbc }, new StationSettings { DbcFile = path });

            Assert.Equal(Plant.GetBms().Voltage, Station.GetView().Bms!.Voltage, 0);
            Assert.InRange(Station.GetView().Bms!.Soc, 59, 61);
            Assert.Null(await Station.StartAsync());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CellVoltagesAreSampledPeriodically()
    {
        await ConnectAsync();
        Station.CellSampleInterval = TimeSpan.FromMilliseconds(500);
        await WaitAsync(() => _cellSamples.Count >= 3, "单体电压采样");
        Assert.All(_cellSamples, c => Assert.Equal(PackLayout.CellCount, c.CellsMv.Count));
    }

    [Fact]
    public async Task RecordsBusTrafficToAscFile()
    {
        await ConnectAsync();
        var path = Path.Combine(Path.GetTempPath(), $"trace-{Guid.NewGuid():N}.asc");
        var recorder = new AscRecorder(path);
        var bus = _bus!;
        void OnReceived(CanFrame f) => recorder.Write(f, transmitted: false);
        void OnSent(CanFrame f) => recorder.Write(f, transmitted: true);
        bus.FrameReceived += OnReceived;
        bus.FrameSent += OnSent;
        try
        {
            await Station.StartAsync();
            await Task.Delay(1500);
            bus.FrameReceived -= OnReceived;
            bus.FrameSent -= OnSent;
            await recorder.DisposeAsync();

            var lines = await File.ReadAllLinesAsync(path);
            Assert.StartsWith("date ", lines[0]);
            Assert.Equal("End TriggerBlock", lines[^1]);
            Assert.Equal(recorder.Count, lines.Count(l => l.Contains("   d 8 ") || l.Contains("   d 4 ") || l.Contains("   d 3 ") || l.Contains("   d 2 ")));
            Assert.Contains(lines, l => l.Contains("18F00001x") && l.Contains("Tx")); // 合闸命令
            Assert.True(recorder.Count > 60);
            if (Environment.GetEnvironmentVariable("KEEP_ASC") is { } keep)
            {
                File.Copy(path, keep, true);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string VendorDbc(uint statusId)
    {
        using var stream = typeof(BmsProtocol).Assembly.GetManifestResourceStream("bms.dbc")!;
        using var reader = new StreamReader(stream);
        var lines = reader.ReadToEnd().Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(" BMS_Status:"))
            {
                lines[i] = $"BO_ {statusId} BMS_Status: 8 BMS";
            }
            else if (lines[i].Contains(" PackVoltage "))
            {
                lines[i] = " SG_ PackVoltage : 7|16@0+ (0.05,0) [0|1000] \"V\" EMS"; // 大端，0.05 V/位
            }
        }

        return string.Join('\n', lines);
    }

    [Fact]
    public async Task ReconnectsAfterDeviceRestart()
    {
        await ConnectAsync();
        var (can, modbus) = (_simulator!.CanPort, _simulator.ModbusPort);
        await _simulator.DisposeAsync();
        await WaitAsync(() => Station.GetView() is { BmsOnline: false, PcsOnline: false }, "离线");

        _simulator = new SimulatorHost(new SimulatorOptions { CanPort = can, ModbusPort = modbus, MeterPort = 0 });
        _simulator.Start();
        await WaitAsync(() => Station.GetView() is { Bms: not null, Pcs: not null }, "重连", 30);
        await WaitAsync(() => Station.Alarms.Active.Count == 0, "告警恢复");
    }

    [Fact]
    public async Task CorruptedCanTrafficIsCountedAndDoesNotCauseFalseAlarms()
    {
        await ConnectAsync(new SimulatorOptions { CorruptRate = 0.05 });
        await Task.Delay(6000);

        var can = Station.GetView().Can;
        Assert.True(can.ParseErrors > 0);
        Assert.True(can.ReceiveRate is > 0.8 and <= 1);
        Assert.Empty(_alarms);
    }
}
