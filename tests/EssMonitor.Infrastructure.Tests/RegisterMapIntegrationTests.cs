using System.Collections.Concurrent;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Protocol.Meter;
using EssMonitor.Protocol.Pcs;
using EssMonitor.Simulator;
using Microsoft.Extensions.Logging.Abstractions;

namespace EssMonitor.Infrastructure.Tests;

/// <summary>
/// 端到端：设备换成另一家的寄存器表（输入寄存器、功能码 16、浮点和低字在前、充电为正、启停值不是 0/1），
/// 上位机只换 JSON 文件，控制和保护都要照常工作。
/// </summary>
public sealed class RegisterMapIntegrationTests : IAsyncLifetime
{
    private static readonly string PcsMap = Path.Combine(AppContext.BaseDirectory, "maps", "pcs-example.json");
    private static readonly string MeterMap = Path.Combine(AppContext.BaseDirectory, "maps", "meter-example.json");

    private readonly ConcurrentQueue<AlarmEvent> _alarms = new();
    private readonly ConcurrentQueue<OperationLog> _operations = new();
    private readonly string _tempMap = Path.Combine(Path.GetTempPath(), $"map-{Guid.NewGuid():N}.json");
    private SimulatorHost _simulator = null!;
    private EssStation _station = null!;

    private BatteryPlant Plant => _simulator.Plant;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _station.DisposeAsync();
        await _simulator.DisposeAsync();
        File.Delete(_tempMap);
    }

    private void Open(string pcsMap, int watchdog = 10, bool meter = false)
    {
        _simulator = new SimulatorHost(new SimulatorOptions
        {
            CanPort = 0, ModbusPort = 0, MeterPort = 0, LoadKw = 60,
            PcsMap = PcsRegisterMap.Load(PcsMap), MeterMap = MeterRegisterMap.Load(MeterMap),
        });
        _simulator.Start();
        _station = new StationSettings
        {
            CanPort = _simulator.CanPort, PcsPort = _simulator.ModbusPort, PcsMapFile = pcsMap, WatchdogSeconds = watchdog,
            Grid = new GridOptions { Enabled = meter, MeterPort = _simulator.MeterPort, MeterMapFile = MeterMap },
        }.CreateStation(NullLoggerFactory.Instance, out _);
        _station.AlarmRaised += _alarms.Enqueue;
        _station.Operation += _operations.Enqueue;
        _station.Open();
    }

    private async Task StartAsync(string pcsMap, int watchdog = 10, bool meter = false)
    {
        Open(pcsMap, watchdog, meter);
        await WaitAsync(() => _station.GetView() is { Bms: not null, Pcs: not null } v && (v.Meter is not null || !meter), "上线");
        Assert.Null(await _station.StartAsync());
    }

    private async Task WaitAsync(Func<bool> condition, string what, int seconds = 20)
    {
        var deadline = Environment.TickCount64 + seconds * 1000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline,
                $"等待超时：{what}。上位机 {_station.State}，PCS {Plant.GetPcs().RunState}，{_station.GetView().PcsProblem}；告警：{string.Join("、", _alarms.Select(a => a.Code))}");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task FullCycleWithLoadLimit()
    {
        await StartAsync(PcsMap, meter: true);

        _station.ManualPowerKw = 100; // 负荷 60 kW，余量 5 kW，只能放 55 kW 左右
        await WaitAsync(() => Plant.GetPcs().ActivePowerKw > 50, "放电");
        await Task.Delay(2000);
        Assert.InRange(Plant.GetPcs().ActivePowerKw, 48, 58);
        Assert.InRange(_station.GetView().Pcs!.ActivePowerKw, 48, 58); // 方向和数值都要读对
        Assert.True(_simulator.Site.GetMeter().PowerKw > 0);

        _station.ManualPowerKw = -40;
        await WaitAsync(() => _station.GetView().Pcs!.ActivePowerKw is > -42 and < -38, "充电");
        Assert.True(Plant.GetBms().Current < -30);

        Assert.Null(await _station.StopAsync());
        Assert.Equal(PcsRunState.Stopped, Plant.GetPcs().RunState);
        Assert.False(Plant.GetBms().ContactorClosed);
        Assert.Empty(_alarms);
    }

    [Fact]
    public async Task WatchdogAndFaultResetUseTheMap()
    {
        await StartAsync(PcsMap, watchdog: 2);
        await Task.Delay(3000);
        Assert.Equal(PcsRunState.Running, Plant.GetPcs().RunState); // 心跳写对了地方，不会误停

        Plant.Inject(FaultScenario.PcsFault);
        await WaitAsync(() => _station.State == StationState.Fault, "故障锁定", 25);
        Assert.Contains(_alarms, a => a.Code == "PCS_FAULT");
        Assert.Null(await _station.ResetFaultAsync());

        Assert.Null(await _station.StartAsync());
        await _station.DisposeAsync(); // 上位机消失
        await WaitAsync(() => Plant.GetPcs() is { RunState: PcsRunState.Stopped, FaultCode: PcsRegisterMap.WatchdogFaultCode }, "看门狗停机");
    }

    [Fact]
    public async Task MissingWatchdogIsReportedAtStart()
    {
        var json = await File.ReadAllTextAsync(PcsMap);
        await File.WriteAllTextAsync(_tempMap, string.Join('\n', json.Split('\n').Where(l => !l.Contains("Heartbeat") && !l.Contains("WatchdogTimeout")))
            .Replace("\"FaultReset\": { \"address\": 2020 },", "\"FaultReset\": { \"address\": 2020 }"));
        await StartAsync(_tempMap);
        Assert.Contains(_operations, o => o.Action == "看门狗" && o.Result.Contains("不会自行停机"));
    }

    /// <summary>寄存器表和设备不符：不能启动，要说明原因；而且轮询不能就此退出。</summary>
    [Theory]
    [InlineData("\"17\": \"Stopped\"", "\"18\": \"Stopped\"", "运行状态值 17")]
    [InlineData("\"RunState\": { \"address\": 1000 }", "\"RunState\": { \"address\": 65535, \"type\": \"UInt16\" }", null)]
    public async Task WrongMapKeepsTheStationFromStarting(string original, string replacement, string? problem)
    {
        var json = await File.ReadAllTextAsync(PcsMap);
        Assert.Contains(original, json);
        await File.WriteAllTextAsync(_tempMap, json.Replace(original, replacement));
        Open(_tempMap);
        await WaitAsync(() => _station.GetView() is { Bms: not null, PcsProblem: not null }, "报告问题");
        await Task.Delay(1000);

        var view = _station.GetView();
        Assert.False(view.PcsOnline);
        Assert.Contains(problem ?? "", view.PcsProblem);
        Assert.Contains($"PCS 未就绪：{view.PcsProblem}", await _station.StartAsync());
        Assert.Equal(PcsRunState.Stopped, Plant.GetPcs().RunState);
    }

    [Fact]
    public void BrokenMapFileIsReportedByName()
    {
        Open(PcsMap);
        File.WriteAllText(_tempMap, "{ \"points\": {} }");
        var ex = Assert.Throws<FormatException>(() => new StationSettings { PcsMapFile = _tempMap }.CreateStation(NullLoggerFactory.Instance, out _));
        Assert.Contains("PCS 寄存器表不可用", ex.Message);
    }
}
