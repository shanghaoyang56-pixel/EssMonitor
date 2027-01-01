using System.Collections.Concurrent;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Protocol.Pcs;
using EssMonitor.Simulator;
using Microsoft.Extensions.Logging.Abstractions;

namespace EssMonitor.Infrastructure.Tests;

public class GridLimiterTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(200);

    private static GridLimiter Limiter(double demand = 0, bool preventExport = true) =>
        new() { Options = new GridOptions { Enabled = true, DemandLimitKw = demand, PreventExport = preventExport, MarginKw = 5 } };

    [Fact]
    public void DischargeStaysBelowLoad()
    {
        var limit = Limiter().Limit(80, 45.27, Tick);
        Assert.Equal(40.2, limit.PowerKw, 6); // 向下取整，不会超
        Assert.Contains("防逆流", limit.Reason);
        Assert.Equal(new PowerLimit(30, null), Limiter().Limit(30, 45, Tick));
        Assert.Equal(0, Limiter().Limit(80, 3, Tick).PowerKw);
        Assert.Equal(0, Limiter().Limit(80, -20, Tick).PowerKw); // 厂区光伏已经在倒送
    }

    [Fact]
    public void ChargingStaysBelowDemandLimit()
    {
        var limit = Limiter(demand: 100).Limit(-80, 60, Tick);
        Assert.Equal(-35, limit.PowerKw, 6);
        Assert.Contains("需量", limit.Reason);
        Assert.Equal(0, Limiter(demand: 100).Limit(-80, 130, Tick).PowerKw); // 负荷自己就超了：停止充电，但不主动放电
        Assert.Equal(-80, Limiter().Limit(-80, 500, Tick).PowerKw); // 没设需量上限
    }

    [Fact]
    public void ExportIsAllowedWhenProtectionIsOff()
    {
        Assert.Equal(80, Limiter(preventExport: false).Limit(80, 10, Tick).PowerKw);
        Assert.Equal(80, Limiter(preventExport: false).Limit(80, null, Tick).PowerKw);
    }

    [Fact]
    public void MissingMeterDataBlocksOnlyTheLimitedDirection()
    {
        Assert.Equal(0, Limiter().Limit(80, null, Tick).PowerKw);
        Assert.Contains("电表", Limiter().Limit(80, null, Tick).Reason);
        Assert.Equal(-80, Limiter().Limit(-80, null, Tick).PowerKw);
        Assert.Equal(0, Limiter(demand: 100).Limit(-80, null, Tick).PowerKw);
    }

    [Fact]
    public void TightensAtOnceButReleasesGradually()
    {
        var limiter = Limiter();
        Assert.Equal(75, limiter.Limit(100, 80, Tick).PowerKw, 6);
        Assert.Equal(15, limiter.Limit(100, 20, Tick).PowerKw, 6);
        Assert.Equal(17, limiter.Limit(100, 80, Tick).PowerKw, 6); // 每秒放开 10 kW
        Assert.Equal(27, limiter.Limit(100, 80, TimeSpan.FromSeconds(30)).PowerKw, 6); // 间隔再长也只算 1 秒
        for (var i = 0; i < 50; i++)
        {
            limiter.Limit(100, 80, Tick);
        }

        Assert.Equal(75, limiter.Limit(100, 80, Tick).PowerKw, 6);
    }

    [Fact]
    public void OptionsAreValidated()
    {
        Assert.Null(new GridOptions().Validate());
        Assert.Contains("有效数字", new GridOptions { MarginKw = double.NaN }.Validate());
        Assert.Contains("余量", new GridOptions { MarginKw = 60 }.Validate());
        Assert.Contains("需量", new GridOptions { DemandLimitKw = 4 }.Validate());
        Assert.Contains("需量", (new StationSettings { Grid = new GridOptions { DemandLimitKw = -1 } }).Validate());
    }

    [Fact]
    public void SustainedExportRaisesWarningButShortExportDoesNot()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        static AlarmInput Input(double export) => new(null, null, true, true, ExportKw: export);
        var engine = new AlarmEngine();
        Assert.Empty(engine.Evaluate(Input(30), t0));
        Assert.Empty(engine.Evaluate(Input(30), t0.AddSeconds(3)));
        Assert.Empty(engine.Evaluate(Input(-5), t0.AddSeconds(4)));
        Assert.Empty(engine.Evaluate(Input(30), t0.AddSeconds(5)));
        var alarm = Assert.Single(engine.Evaluate(Input(30), t0.AddSeconds(10)));
        Assert.Equal((AlarmEngine.GridExportCode, AlarmLevel.Warning), (alarm.Code, alarm.Level));
        Assert.True(Assert.Single(engine.Evaluate(Input(-5), t0.AddSeconds(11))).Recovered);
    }
}

/// <summary>端到端：上位机读真实 TCP 上的电表，控制模拟储能柜，检查并网点的实际功率。</summary>
public sealed class GridIntegrationTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<AlarmEvent> _alarms = new();
    private readonly ConcurrentQueue<EssSample> _samples = new();
    private SimulatorHost _simulator = null!;
    private ModbusRelay _meterRelay = null!;
    private EssStation _station = null!;

    private double GridKw => _simulator.Site.GetMeter().PowerKw;
    private double PcsKw => _simulator.Plant.GetPcs().ActivePowerKw;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _station.DisposeAsync();
        await _meterRelay.DisposeAsync();
        await _simulator.DisposeAsync();
    }

    private async Task StartAsync(double loadKw, double demandKw = 0)
    {
        _simulator = new SimulatorHost(new SimulatorOptions { CanPort = 0, ModbusPort = 0, MeterPort = 0, LoadKw = loadKw });
        _simulator.Start();
        _meterRelay = new ModbusRelay(_simulator.MeterPort);
        await OpenAsync(demandKw);
        await WaitAsync(() => _station.GetView() is { Bms: not null, Pcs: not null, Meter: not null }, "上线");
        Assert.Null(await _station.StartAsync());
    }

    private Task OpenAsync(double demandKw = 0)
    {
        _station = new StationSettings
        {
            CanPort = _simulator.CanPort, PcsPort = _simulator.ModbusPort, PcsUnitId = PcsRegisterMap.UnitId,
            Grid = new GridOptions { Enabled = true, MeterPort = _meterRelay.Port, DemandLimitKw = demandKw },
        }.CreateStation(NullLoggerFactory.Instance, out _);
        _station.AlarmRaised += _alarms.Enqueue;
        _station.SampleProduced += _samples.Enqueue;
        _station.Open();
        return Task.CompletedTask;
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

    /// <summary>持续观察一段时间，返回并网点功率的最小值和最大值。</summary>
    private async Task<(double Min, double Max)> ObserveGridAsync(double seconds)
    {
        double min = double.MaxValue, max = double.MinValue;
        var end = Environment.TickCount64 + seconds * 1000;
        while (Environment.TickCount64 < end)
        {
            var kw = GridKw;
            (min, max) = (Math.Min(min, kw), Math.Max(max, kw));
            await Task.Delay(20);
        }

        return (min, max);
    }

    [Fact]
    public async Task DischargeFollowsLoadAndNeverExports()
    {
        await StartAsync(loadKw: 60);
        _station.ManualPowerKw = 100;

        var ramp = await ObserveGridAsync(4); // 包括功率爬升过程
        Assert.True(ramp.Min > 0, $"爬升时倒送 {ramp.Min:0.0} kW");
        var steady = await ObserveGridAsync(4);
        Assert.InRange(steady.Min, 1, 10);
        Assert.InRange(steady.Max, 1, 10); // 稳定在余量附近，没有振荡
        Assert.Contains("防逆流", _station.GetView().LimitReason);
        Assert.InRange(_station.GetView().LoadKw!.Value, 57, 63);
        Assert.Contains(_samples, s => s.MeterKw is > 0);
        Assert.Empty(_alarms);
    }

    [Fact]
    public async Task SuddenLoadDropIsCorrectedWithinSeconds()
    {
        await StartAsync(loadKw: 120);
        _station.ManualPowerKw = 100;
        await WaitAsync(() => PcsKw > 95, "满功率放电");

        _simulator.Site.LoadKw = 24;
        await WaitAsync(() => GridKw < -50, "负荷骤降造成短暂倒送", 2);
        await WaitAsync(() => GridKw >= 0, "消除倒送", 3);

        // 电表和 PCS 的读数不是同一时刻的，骤降后负荷会被短暂高估，刚恢复时可能在 0 附近擦一下；不能超过倒送告警的 1 kW。
        var settling = await ObserveGridAsync(2);
        Assert.True(settling.Min > -1, $"恢复过程中又倒送 {settling.Min:0.0} kW");
        var after = await ObserveGridAsync(3);
        Assert.True(after.Min >= 0, $"又倒送 {after.Min:0.0} kW");
        Assert.InRange(PcsKw, 10, 24); // 仍在给剩余负荷供电，没有停机
        Assert.Equal(StationState.Running, _station.State);
        Assert.Empty(_alarms); // 时间短，不报倒送
    }

    [Fact]
    public async Task ChargingRespectsDemandLimit()
    {
        await StartAsync(loadKw: 60, demandKw: 110);
        _station.ManualPowerKw = -100;
        var ramp = await ObserveGridAsync(4);
        Assert.True(ramp.Max < 110, $"超需量：{ramp.Max:0.0} kW");
        var steady = await ObserveGridAsync(3);
        Assert.InRange(steady.Min, 98, 110);
        Assert.InRange(steady.Max, 98, 110);
        Assert.Contains("需量", _station.GetView().LimitReason);
    }

    [Fact]
    public async Task LosingTheMeterStopsDischargeWithoutTrippingAndRecovers()
    {
        await StartAsync(loadKw: 120);
        _station.ManualPowerKw = 50;
        await WaitAsync(() => PcsKw > 45, "放电");

        _meterRelay.Cut();
        await WaitAsync(() => Math.Abs(PcsKw) < 1, "停止放电", 8);
        Assert.Equal(StationState.Running, _station.State);
        Assert.Contains("电表", _station.GetView().LimitReason);
        await WaitAsync(() => _alarms.Any(a => a is { Code: AlarmEngine.MeterOfflineCode, Level: AlarmLevel.Warning }), "电表告警");

        _meterRelay.Restore();
        await WaitAsync(() => PcsKw > 45, "恢复放电", 20);
        Assert.Contains(_alarms, a => a is { Code: AlarmEngine.MeterOfflineCode, Recovered: true });
    }

    [Fact]
    public async Task RestartedHostKeepsPowerWhileTheMeterIsConnecting()
    {
        await StartAsync(loadKw: 120);
        _station.ManualPowerKw = 55;
        await WaitAsync(() => PcsKw > 50, "放电");
        await _station.DisposeAsync();

        _meterRelay.Cut(); // 让电表比 BMS、PCS 晚连上
        await OpenAsync();
        for (var i = 0; i < 250; i++)
        {
            if (i == 25)
            {
                _meterRelay.Restore();
            }

            Assert.True(PcsKw > 50, $"接管时功率掉到 {PcsKw:0.0} kW");
            await Task.Delay(20);
        }

        Assert.Equal(StationState.Running, _station.State);
        Assert.Equal(55, _station.ManualPowerKw);
    }
}
