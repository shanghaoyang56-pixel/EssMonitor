using System.Collections.Concurrent;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Modbus;
using EssMonitor.Infrastructure.Pcs;
using EssMonitor.Protocol.Pcs;
using EssMonitor.Simulator;
using Microsoft.Extensions.Logging.Abstractions;

namespace EssMonitor.Infrastructure.Tests;

/// <summary>保护在异常条件下是否仍然有效：数据只剩一部分、停机停到一半断网、时钟回拨等。</summary>
public sealed class ProtectionTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<AlarmEvent> _alarms = new();
    private readonly ConcurrentQueue<OperationLog> _operations = new();
    private readonly ConcurrentQueue<EssSample> _samples = new();
    private readonly ShiftableClock _clock = new();
    private readonly SimulatorHost _simulator = new(new SimulatorOptions { CanPort = 0, ModbusPort = 0, MeterPort = 0 });
    private ModbusRelay _relay = null!;
    private EssStation _station = null!;

    private BatteryPlant Plant => _simulator.Plant;

    public Task InitializeAsync()
    {
        _simulator.Start();
        _relay = new ModbusRelay(_simulator.ModbusPort);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _station.DisposeAsync();
        await _relay.DisposeAsync();
        await _simulator.DisposeAsync();
    }

    private async Task StartRunningAsync(double powerKw, int watchdogSeconds = 10)
    {
        var logger = NullLogger.Instance;
        _station = new EssStation(SlcanBus.OverTcp("127.0.0.1", _simulator.CanPort, logger),
            new PcsClient(new TcpModbusLink("127.0.0.1", _relay.Port), PcsRegisterMap.UnitId, logger), new AlarmEngine(), logger, _clock)
        {
            Watchdog = TimeSpan.FromSeconds(watchdogSeconds),
            StepTimeout = TimeSpan.FromSeconds(3),
        };
        _station.AlarmRaised += _alarms.Enqueue;
        _station.Operation += _operations.Enqueue;
        _station.SampleProduced += _samples.Enqueue;
        _station.Open();
        await WaitAsync(() => _station.GetView() is { Bms: not null, Pcs: not null }, "上线");
        Assert.Null(await _station.StartAsync());
        _station.ManualPowerKw = powerKw;
        await WaitAsync(() => Math.Abs(Plant.GetPcs().ActivePowerKw - powerKw) < 3, "功率到位");
    }

    private async Task WaitAsync(Func<bool> condition, string what, int seconds = 20)
    {
        var deadline = Environment.TickCount64 + seconds * 1000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, $"等待超时：{what}。{Describe()}");
            await Task.Delay(50);
        }
    }

    /// <summary>失败时附上现场状态，否则 CI 上偶发的问题无从查起。</summary>
    private string Describe()
    {
        var pcs = Plant.GetPcs();
        return $"上位机 {_station.State}，PCS {pcs.RunState} 故障码 0x{pcs.FaultCode:X2} 设定 {pcs.PowerSetpointKw} kW；" +
               $"操作：{string.Join("、", _operations.Select(o => $"{o.Action}={o.Result}"))}；告警：{string.Join("、", _alarms.Select(x => x.Code))}";
    }

    [Fact]
    public async Task StaleProtectionDataStopsTheDeviceEvenThoughBmsIsOnline()
    {
        await StartRunningAsync(-60);
        Plant.Inject(FaultScenario.BmsPartial);

        await WaitAsync(() => _station.State == StationState.Fault, "保护停机");
        Assert.True(_station.GetView().BmsOnline);
        Assert.Contains(_alarms, a => a.Code == "BMS_DATA" && a.Message.Contains("BMS_Extremes") && a.Message.Contains("BMS_Alarm"));
        Assert.False(Plant.GetBms().ContactorClosed);

        Plant.Inject(FaultScenario.None);
        await WaitAsync(() => _station.GetView().Bms is not null, "数据恢复");
        Assert.Null(await _station.ResetFaultAsync());
    }

    [Fact]
    public async Task UnfinishedShutdownIsCompletedOnceTheLinkIsBack()
    {
        await StartRunningAsync(60, watchdogSeconds: 0); // 看门狗关闭，只能靠上位机停机
        _relay.Cut();
        await WaitAsync(() => _station.State == StationState.Fault, "故障锁定");
        Assert.True(_station.GetView().ShutdownIncomplete);
        Assert.True(Plant.GetBms().Current > 50); // 命令送不到，设备还在放电
        Assert.True(Plant.GetBms().ContactorClosed); // 有电流，不强行分闸

        _relay.Restore();
        await WaitAsync(() => Plant.GetPcs().RunState == PcsRunState.Stopped && !Plant.GetBms().ContactorClosed, "补完停机");
        await WaitAsync(() => _operations.Any(o => o.Action == "补停机"), "操作记录");
        Assert.Equal(StationState.Fault, _station.State); // 仍要人工复位
        Assert.Null(await _station.ResetFaultAsync());
        Assert.Equal(StationState.Stopped, _station.State);
    }

    [Fact]
    public async Task WatchdogIsNotFedWhileLockedWithPcsStillRunning()
    {
        await StartRunningAsync(60, watchdogSeconds: 2);
        _relay.BlockStopCommand = true;
        await _station.StopAsync();
        Assert.Equal(StationState.Fault, _station.State);

        await WaitAsync(() => Plant.GetPcs() is { RunState: PcsRunState.Stopped, FaultCode: PcsRegisterMap.WatchdogFaultCode }, "看门狗停机");
        await WaitAsync(() => !Plant.GetBms().ContactorClosed, "分闸");
    }

    [Fact]
    public async Task ShortWatchdogDoesNotTripInNormalOperation()
    {
        await StartRunningAsync(40, watchdogSeconds: 1);
        await Task.Delay(5000);
        Assert.Equal(0u, Plant.GetPcs().FaultCode);
        Assert.Equal(StationState.Running, _station.State);
    }

    [Fact]
    public async Task SingleReconnectDoesNotTripTheWatchdog()
    {
        await StartRunningAsync(40, watchdogSeconds: 2);
        for (var i = 0; i < 4; i++)
        {
            _relay.Cut(); // 只断一下，马上恢复；重连要等 1 秒
            _relay.Restore();
            await Task.Delay(2300);
            Assert.True(Plant.GetPcs().FaultCode == 0, $"第 {i + 1} 次断线后看门狗误动作");
        }

        Assert.Equal(StationState.Running, _station.State);
    }

    [Fact]
    public async Task ResetIsRefusedWhileThePcsIsStillRunning()
    {
        await StartRunningAsync(60, watchdogSeconds: 0);
        _relay.BlockStopCommand = true;
        await _station.StopAsync();

        Assert.Contains("没有完全停下", await _station.ResetFaultAsync());
        Assert.Equal(StationState.Fault, _station.State);

        _relay.BlockStopCommand = false;
        var problem = await _station.ResetFaultAsync();
        for (var i = 0; i < 10 && problem is not null; i++)
        {
            await Task.Delay(1000); // 上一条写失败断开了连接，等它重连
            problem = await _station.ResetFaultAsync();
        }

        Assert.Null(problem);
        Assert.Equal(PcsRunState.Stopped, Plant.GetPcs().RunState);
    }

    [Fact]
    public async Task CriticalAlarmDuringNormalStopStillLocks()
    {
        await StartRunningAsync(100);
        var stop = _station.StopAsync();
        await WaitAsync(() => _station.State == StationState.Stopping, "停机中");
        Plant.Inject(FaultScenario.PcsFault);

        Assert.Contains("保护", await stop);
        Assert.Equal(StationState.Fault, _station.State);
    }

    [Fact]
    public async Task ClockRollbackDoesNotInterruptSampling()
    {
        await StartRunningAsync(30);
        await WaitAsync(() => !_samples.IsEmpty, "采样");
        _clock.Offset = TimeSpan.FromHours(-1); // 对时把系统时间往回拨
        var before = _samples.Count;
        await WaitAsync(() => _samples.Count >= before + 3, "回拨后继续采样", 8);
    }

    [Fact]
    public async Task InvalidPowerIsTreatedAsZero()
    {
        await StartRunningAsync(50);
        _station.ManualPowerKw = double.NaN;
        await WaitAsync(() => Math.Abs(Plant.GetPcs().ActivePowerKw) < 1, "功率归零", 8);
        Assert.Equal(StationState.Running, _station.State);
    }

    private sealed class ShiftableClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }
}
