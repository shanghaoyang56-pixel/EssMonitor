using System.Collections.Concurrent;
using System.IO.Ports;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Meter;
using EssMonitor.Infrastructure.Modbus;
using EssMonitor.Infrastructure.Pcs;
using EssMonitor.Protocol.Pcs;
using EssMonitor.Simulator;
using Microsoft.Extensions.Logging.Abstractions;

namespace EssMonitor.Infrastructure.Tests;

/// <summary>PCS 和电表挂在同一条 RS485 总线上（Modbus RTU，9600 波特率）。</summary>
public sealed class Rs485Tests : IAsyncLifetime
{
    private const byte PcsUnit = PcsRegisterMap.UnitId;
    private const byte MeterUnit = SimulatorHost.Rs485MeterUnitId;

    private readonly FakeRs485Bus _bus = new(9600);
    private readonly RtuModbusLink _link;
    private readonly PcsClient _pcs;
    private readonly MeterClient _meter;
    private readonly SimulatorHost _simulator;
    private EssStation? _station;

    public Rs485Tests()
    {
        _simulator = new SimulatorHost(new SimulatorOptions { CanPort = 0, ModbusPort = 0, MeterPort = 0, LoadKw = 60, OpenRs485 = _bus.OpenSlaves });
        _link = new RtuModbusLink("COM7 @ 9600", 9600, _bus.OpenMaster);
        _pcs = new PcsClient(_link, PcsUnit, NullLogger.Instance);
        _meter = new MeterClient(_link, MeterUnit, NullLogger.Instance);
    }

    public Task InitializeAsync()
    {
        _simulator.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_station is not null)
        {
            await _station.DisposeAsync();
        }

        await _pcs.DisposeAsync();
        await _meter.DisposeAsync();
        await _simulator.DisposeAsync();
    }

    private async Task OpenAsync()
    {
        _pcs.Open();
        _meter.Open();
        await WaitAsync(() => _pcs.IsOnline && _meter.IsOnline, "两台设备上线");
    }

    private static async Task WaitAsync(Func<bool> condition, string what, int seconds = 15)
    {
        var deadline = Environment.TickCount64 + seconds * 1000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, $"等待超时：{what}");
            await Task.Delay(20);
        }
    }

    /// <summary>观察一段时间，期间不断喂狗；返回 PCS 数据最长多久没更新（秒）。</summary>
    private async Task<double> ObserveAsync(double seconds, Action? check = null)
    {
        var (worst, last, lastAt) = (0L, _pcs.GetSnapshot().Time, Environment.TickCount64);
        var end = Environment.TickCount64 + seconds * 1000;
        while (Environment.TickCount64 < end)
        {
            _pcs.Beat();
            check?.Invoke();
            var time = _pcs.GetSnapshot().Time;
            if (time != last)
            {
                (last, lastAt) = (time, Environment.TickCount64);
            }

            worst = Math.Max(worst, Environment.TickCount64 - lastAt);
            await Task.Delay(20);
        }

        return worst / 1000.0;
    }

    [Fact]
    public async Task StationControlsPowerAndFollowsMeterOnOneBus()
    {
        var alarms = new ConcurrentQueue<AlarmEvent>();
        var can = SlcanBus.OverTcp("127.0.0.1", _simulator.CanPort, NullLogger.Instance);
        _station = new EssStation(can, _pcs, new AlarmEngine(new AlarmThresholds()), NullLogger.Instance, meter: _meter);
        _station.Grid.Options = new GridOptions { Enabled = true };
        _station.AlarmRaised += alarms.Enqueue;
        _station.Open();
        await WaitAsync(() => _station.GetView() is { Bms: not null, Pcs: not null, Meter: not null }, "上线");
        Assert.Null(await _station.StartAsync());
        _station.ManualPowerKw = 100;

        await WaitAsync(() => _simulator.Plant.GetPcs().ActivePowerKw > 50, "放电");
        var end = Environment.TickCount64 + 4000;
        while (Environment.TickCount64 < end)
        {
            Assert.InRange(_simulator.Site.GetMeter().PowerKw, 0, 15); // 负荷 60 kW：不倒送，也没有多取
            await Task.Delay(20);
        }

        await _station.StopAsync();
        Assert.NotEqual(PcsRunState.Running, _simulator.Plant.GetPcs().RunState);
        Assert.DoesNotContain(alarms, a => a.Code.EndsWith("_OFFLINE", StringComparison.Ordinal));
        Assert.Equal(1, _bus.Opened);
    }

    [Fact]
    public async Task SilentMeterDoesNotStarvePcsHeartbeat()
    {
        await OpenAsync();
        await _pcs.SetWatchdogAsync(TimeSpan.FromSeconds(3));
        await ObserveAsync(1);
        await _pcs.SetRunningAsync(true);

        _bus.SilentUnit = MeterUnit;
        var gap = await ObserveAsync(8);
        Assert.False(_meter.IsOnline);
        Assert.True(gap < 2, $"PCS 有 {gap:0.0} 秒没有更新");
        Assert.Equal(PcsRunState.Running, _pcs.GetSnapshot().RunState); // 看门狗没有误动作

        _bus.SilentUnit = -1;
        await ObserveAsync(0.1);
        var deadline = Environment.TickCount64 + 15000;
        while (!_meter.IsOnline)
        {
            Assert.True(Environment.TickCount64 < deadline, "电表没有恢复");
            await ObserveAsync(0.1);
        }

        Assert.Equal(1, _bus.Opened); // 一台设备掉线，不能关掉大家共用的串口
    }

    [Fact]
    public async Task CorruptedAnswersAreResentAndNeverUsed()
    {
        await OpenAsync();
        _bus.CorruptEvery = 5;
        var gap = await ObserveAsync(5, () =>
        {
            Assert.InRange(_meter.GetSnapshot().PowerKw, 55, 65);
            Assert.True(_pcs.IsOnline && _meter.IsOnline);
        });
        Assert.True(_pcs.Errors + _meter.Errors > 3, "没有弄坏应答，测试无效");
        Assert.Equal(LinkState.Connected, _pcs.State);
        Assert.True(gap < 1.5, $"PCS 有 {gap:0.0} 秒没有更新");
    }

    /// <summary>串口一直开着，所以轮询在退避等待时，停机之类的命令也要能立即发出。</summary>
    [Fact]
    public async Task CommandsGoOutWithoutWaitingForTheNextPoll()
    {
        await OpenAsync();
        await _pcs.SetRunningAsync(true);
        _bus.SilentUnit = PcsUnit;
        await WaitAsync(() => !_pcs.IsOnline, "PCS 离线");
        await Task.Delay(2000); // 让退避时间变长

        _bus.SilentUnit = -1;
        await _pcs.SetRunningAsync(false);
        await WaitAsync(() => _simulator.Plant.GetPcs().RunState == PcsRunState.Stopped, "停机", seconds: 1);
    }

    /// <summary>
    /// 从站地址和长度都相同的两次读取，只看应答分不出是哪一次的，只能靠超时后等总线安静、丢掉迟到的应答。
    /// </summary>
    [Fact]
    public async Task LateAnswerIsNotTakenForTheNextRequest()
    {
        var master = await _link.ConnectAsync(CancellationToken.None);
        await master.WriteMultipleRegistersAsync(PcsUnit, 101, [0, 0, 0, 77]); // 104 号是看门狗时限
        var timeouts = 0;
        for (var delay = 480; delay <= 530; delay += 10) // 跨过 500 ms 的超时，总有几次正好落在下一次请求里
        {
            _bus.DelayMs = delay;
            try
            {
                await master.ReadHoldingRegistersAsync(PcsUnit, 4, 1); // 电网频率
            }
            catch (TimeoutException)
            {
                timeouts++;
                _link.Fail();
            }

            _bus.DelayMs = 0;
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(77, (await master.ReadHoldingRegistersAsync(PcsUnit, 104, 1))[0]);
            }
        }

        Assert.True(timeouts > 0, "没有超时，测试无效");
    }

    [Fact]
    public async Task ReopensPortAfterUnplugAndReportsWhy()
    {
        await OpenAsync();
        _bus.Unplugged = true;
        await WaitAsync(() => _pcs.Problem is not null && _meter.Problem is not null, "报告串口打不开");
        Assert.StartsWith("打开串口 COM7 @ 9600 失败", _pcs.Problem);
        await Assert.ThrowsAsync<IOException>(() => _pcs.SetPowerAsync(0));

        _bus.Unplugged = false;
        await WaitAsync(() => _pcs.IsOnline && _meter.IsOnline && _pcs.Problem is null && _meter.Problem is null, "重新插上后恢复");
    }

    [Theory]
    [InlineData(null, 9600, Parity.None, 2, "COM7", 9600)] // 共用串口，参数一致、地址不同
    [InlineData(null, 9600, Parity.None, 1, "COM8", 19200)] // 两个串口互不影响
    [InlineData("从站地址不能相同", 9600, Parity.None, 1, "com7", 9600)]
    [InlineData("必须相同", 9600, Parity.None, 2, "COM7", 19200)]
    [InlineData("必须相同", 9600, Parity.Even, 2, "COM7", 9600)]
    [InlineData("1–247", 9600, Parity.None, 0, "COM8", 9600)]
    [InlineData("波特率", 300, Parity.None, 2, "COM8", 9600)]
    [InlineData("已用于 CAN", 9600, Parity.None, 2, "COM3", 9600)]
    [InlineData("不能为空", 9600, Parity.None, 2, " ", 9600)]
    public void ValidatesSerialSettings(string? expected, int pcsBaud, Parity pcsParity, int meterUnit, string meterPort, int meterBaud)
    {
        var settings = new StationSettings
        {
            UseSerialCan = true, SerialPort = "COM3",
            PcsUseSerial = true, PcsSerial = new SerialLine { Port = "COM7", BaudRate = pcsBaud, Parity = pcsParity },
            Grid = new GridOptions
            {
                Enabled = true, MeterUseSerial = true, MeterUnitId = (byte)meterUnit,
                MeterSerial = new SerialLine { Port = meterPort, BaudRate = meterBaud },
            },
        };
        var problem = settings.Validate();
        if (expected is null)
        {
            Assert.Null(problem);
        }
        else
        {
            Assert.Contains(expected, problem);
        }
    }
}
