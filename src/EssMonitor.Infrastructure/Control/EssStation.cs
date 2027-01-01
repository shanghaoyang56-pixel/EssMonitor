using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Alarms;
using EssMonitor.Infrastructure.Bms;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Infrastructure.Meter;
using EssMonitor.Infrastructure.Pcs;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Can;
using Microsoft.Extensions.Logging;

namespace EssMonitor.Infrastructure.Control;

public enum StationState
{
    Stopped,
    Starting,
    Running,
    Stopping,

    /// <summary>保护停机后锁定，需要人工确认并复位。</summary>
    Fault,
}

public enum ControlMode
{
    Manual,
    Schedule,
}

/// <summary>
/// 界面一次刷新需要的全部状态。ShutdownIncomplete 表示停机有步骤没完成，设备可能还在运行。
/// HasMeter 表示接了并网点电表，Meter 在电表离线时为 null。
/// PcsProblem、MeterProblem 是能连上但读不到有效数据的原因。
/// </summary>
public sealed record StationView(
    StationState State,
    BmsSnapshot? Bms,
    PcsSnapshot? Pcs,
    bool BmsOnline,
    bool PcsOnline,
    double RequestedKw,
    double DispatchedKw,
    string? LimitReason,
    IReadOnlyList<AlarmEvent> ActiveAlarms,
    CanStatistics Can,
    bool ShutdownIncomplete,
    bool HasMeter,
    MeterSnapshot? Meter,
    string? PcsProblem,
    string? MeterProblem)
{
    /// <summary>厂区负荷 = 并网点功率 + PCS 功率。</summary>
    public double? LoadKw => EssStation.LoadOf(Meter, Pcs);
}

/// <summary>
/// 储能站控制核心：启停状态机、功率调度、保护联锁。
/// </summary>
/// <remarks>
/// 启动顺序：检查 → 合接触器 → 启动 PCS → 给功率。
/// 停机顺序相反：功率降到 0 → 停 PCS → 分接触器。接触器带载分断会拉弧，所以电流没降下来就不分闸。
/// 主循环 200 ms 一次；出现二级告警时在同一个周期内触发保护停机，并锁定到人工复位。
/// </remarks>
public sealed class EssStation : IAsyncDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MeterAdoptWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ShutdownRetryInterval = TimeSpan.FromSeconds(5);
    private const double SafeOpenCurrent = 5;

    private readonly ICanBus _bus;
    private readonly BmsClient _bms;
    private readonly PcsClient _pcs;
    private readonly MeterClient? _meter;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _sequence = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();

    private CancellationTokenSource? _startCts;
    private Task? _loop;
    private Task _protection = Task.CompletedTask;
    private Task _dispatchTask = Task.CompletedTask;
    private StationState _state = StationState.Stopped;
    private double _manualPower;
    private double _requested;
    private double _dispatched;
    private string? _limitReason;
    private DateTimeOffset _lastWrite;
    private DateTimeOffset _lastSample;
    private DateTimeOffset _lastCellSample;
    private bool _bmsSeen;
    private bool _pcsSeen;
    private bool _meterSeen;
    private long _lastGridLimit;
    private long _openedAt;
    private bool _adoptChecked;
    private bool _protectionTripped;
    private bool _shutdownIncomplete;
    private long _lastShutdown;

    public EssStation(ICanBus bus, PcsClient pcs, AlarmEngine alarms, ILogger logger, TimeProvider? time = null, DbcDatabase? dbc = null,
        MeterClient? meter = null)
    {
        _bus = bus;
        _pcs = pcs;
        _meter = meter;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _bms = new BmsClient(bus, logger, _time, dbc);
        Alarms = alarms;
        Alarms.Reset();
    }

    public AlarmEngine Alarms { get; }

    public PowerLimiter Limiter { get; } = new();

    /// <summary>并网点限制，只在接了电表时起作用。</summary>
    public GridLimiter Grid { get; } = new();

    public PowerSchedule Schedule { get; set; } = PowerSchedule.Default;

    /// <summary>PCS 看门狗时限，启动时写给 PCS。</summary>
    public TimeSpan Watchdog { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>启停每一步等待设备响应的时限。</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>多久记录一次全部电芯电压。</summary>
    public TimeSpan CellSampleInterval { get; set; } = TimeSpan.FromSeconds(30);

    public ControlMode Mode { get; set; } = ControlMode.Manual;

    public double ManualPowerKw
    {
        get { lock (_lock) { return _manualPower; } }
        set { lock (_lock) { _manualPower = value; } }
    }

    public StationState State
    {
        get { lock (_lock) { return _state; } }
    }

    /// <summary>以下事件都在后台线程上触发。</summary>
    public event Action<EssSample>? SampleProduced;
    public event Action<CellSample>? CellSampleProduced;
    public event Action<AlarmEvent>? AlarmRaised;
    public event Action<OperationLog>? Operation;

    public void Open()
    {
        _openedAt = _time.GetTimestamp();
        _bus.Open();
        _pcs.Open();
        _meter?.Open();
        _loop ??= Task.Run(MainLoopAsync);
    }

    public StationView GetView()
    {
        var bms = _bms.GetSnapshot();
        var (bmsOnline, pcsOnline) = (_bms.IsOnline, _pcs.IsOnline);
        lock (_lock)
        {
            return new StationView(_state, bmsOnline && bms.IsComplete ? bms : null, pcsOnline ? _pcs.GetSnapshot() : null,
                bmsOnline, pcsOnline, _requested, _dispatched, _limitReason, Alarms.Active, _bms.GetStatistics(), _shutdownIncomplete,
                _meter is not null, OnlineMeter(), _pcs.Problem, _meter?.Problem);
        }
    }

    /// <summary>由并网点功率和 PCS 功率推算负荷；缺任何一个都算不出来。</summary>
    internal static double? LoadOf(MeterSnapshot? meter, PcsSnapshot? pcs) => meter?.PowerKw + pcs?.ActivePowerKw;

    private MeterSnapshot? OnlineMeter() => _meter is { IsOnline: true } meter ? meter.GetSnapshot() : null;

    /// <summary>启动。成功返回 null，否则返回失败原因。</summary>
    public async Task<string?> StartAsync()
    {
        await _sequence.WaitAsync(_cts.Token);
        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        try
        {
            if (Precheck() is { } problem)
            {
                Log("启动", $"拒绝：{problem}");
                return problem;
            }

            lock (_lock)
            {
                _startCts = startCts;
                _state = StationState.Starting;
            }

            var ct = startCts.Token;
            await _pcs.SetWatchdogAsync(Watchdog, ct);
            if (Watchdog > TimeSpan.Zero && !_pcs.HasWatchdog)
            {
                Log("看门狗", "不可用：PCS 寄存器表没有心跳，上位机断开后 PCS 不会自行停机");
            }

            await _pcs.SetPowerAsync(0, ct);
            if (!_bms.GetSnapshot().ContactorClosed)
            {
                var ack = await _bms.SendCommandAsync(BmsCommand.CloseContactor, ct);
                if (ack != BmsAckResult.Accepted)
                {
                    throw new IOException(ack is null ? "BMS 没有应答合闸命令" : "BMS 拒绝合闸");
                }

                await WaitAsync(() => _bms.GetSnapshot().ContactorClosed, "等待接触器闭合超时", ct);
            }

            await _pcs.SetRunningAsync(true, ct);
            await WaitAsync(() => _pcs.GetSnapshot().RunState == PcsRunState.Running, "等待 PCS 启动超时", ct);

            lock (_lock)
            {
                ct.ThrowIfCancellationRequested();
                _state = StationState.Running;
                _dispatched = 0;
                _lastWrite = default;
            }

            Log("启动", "成功");
            return null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            if (_cts.IsCancellationRequested)
            {
                throw;
            }

            var reason = ex is OperationCanceledException ? "启动过程中触发保护" : ex.Message;
            Log("启动", $"失败：{reason}");
            var clean = await ShutdownAsync();
            SetState(startCts.IsCancellationRequested || !clean ? StationState.Fault : StationState.Stopped);
            return reason;
        }
        finally
        {
            lock (_lock)
            {
                _startCts = null;
            }

            _sequence.Release();
        }
    }

    /// <summary>正常停机。成功返回 null，否则返回失败原因。</summary>
    public Task<string?> StopAsync() => StopCoreAsync("停机", StationState.Stopped);

    /// <summary>故障复位：清 BMS、PCS 故障；二级告警全部消失、并且设备确实停下后才解除锁定。</summary>
    public async Task<string?> ResetFaultAsync()
    {
        await _sequence.WaitAsync(_cts.Token);
        try
        {
            if (_bms.IsOnline && _bms.GetSnapshot().Faults != BmsFaults.None)
            {
                await _bms.SendCommandAsync(BmsCommand.ClearFault, _cts.Token);
            }

            if (_pcs.IsOnline && _pcs.GetSnapshot().RunState == PcsRunState.Fault)
            {
                await _pcs.ResetFaultAsync(_cts.Token);
            }

            try
            {
                await WaitAsync(() => Alarms.FirstCritical is null, "", _cts.Token);
            }
            catch (TimeoutException)
            {
                var remaining = Alarms.FirstCritical?.Message ?? "未知";
                Log("故障复位", $"失败，告警仍存在：{remaining}");
                return $"告警仍存在：{remaining}";
            }

            if (ShutdownIncomplete && !await ShutdownAsync())
            {
                Log("故障复位", "失败，设备没有完全停下");
                return "设备没有完全停下，请检查现场设备";
            }

            lock (_lock)
            {
                _protectionTripped = false;
                if (_state == StationState.Fault)
                {
                    _state = StationState.Stopped;
                }
            }

            Log("故障复位", "成功");
            return null;
        }
        catch (IOException ex)
        {
            Log("故障复位", $"失败：{ex.Message}");
            return ex.Message;
        }
        finally
        {
            _sequence.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        await _cts.CancelAsync();
        if (_loop is not null)
        {
            await _loop;
        }

        try
        {
            await Task.WhenAll(_protection, _dispatchTask);
        }
        catch (OperationCanceledException)
        {
        }

        _bms.Dispose();
        await _bus.DisposeAsync();
        await _pcs.DisposeAsync();
        if (_meter is not null)
        {
            await _meter.DisposeAsync();
        }
    }

    /// <summary>上次停机有步骤失败，设备可能还在运行或没有分闸。</summary>
    private bool ShutdownIncomplete
    {
        get { lock (_lock) { return _shutdownIncomplete; } }
    }

    private string? Precheck()
    {
        lock (_lock)
        {
            if (_state != StationState.Stopped)
            {
                return _state == StationState.Fault ? "处于故障锁定，请先复位" : "当前状态不能启动";
            }
        }

        return !_bms.IsOnline || !_bms.GetSnapshot().IsComplete ? "BMS 未就绪"
            : !_pcs.IsOnline ? _pcs.Problem is { } reason ? $"PCS 未就绪：{reason}" : "PCS 未就绪"
            : Alarms.FirstCritical is { } alarm ? $"存在二级告警：{alarm.Message}"
            : null;
    }

    private async Task<string?> StopCoreAsync(string action, StationState finalState)
    {
        await _sequence.WaitAsync(_cts.Token);
        try
        {
            if (State is StationState.Stopped or StationState.Fault)
            {
                return null;
            }

            SetState(StationState.Stopping);
            var clean = await ShutdownAsync();
            bool tripped;
            lock (_lock)
            {
                // 正常停机途中出现二级告警，同样要锁定。
                tripped = _protectionTripped && finalState != StationState.Fault;
                _state = clean && !tripped ? finalState : StationState.Fault;
            }

            var problem = !clean ? "停机没有完全执行，请检查现场设备" : tripped ? "设备已停机，但停机过程中触发了保护，已锁定" : null;
            Log(action, problem ?? "成功");
            return problem;
        }
        finally
        {
            _sequence.Release();
        }
    }

    /// <summary>降功率 → 停 PCS → 分接触器。某一步失败也继续尽力执行后面的步骤。</summary>
    private async Task<bool> ShutdownAsync()
    {
        var ct = _cts.Token;
        var clean = true;

        async Task Step(string name, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                clean = false;
                _logger.LogError("停机步骤失败：{Step}，{Message}", name, ex.Message);
            }
        }

        await Step("功率清零", () => _pcs.SetPowerAsync(0, ct));
        lock (_lock)
        {
            (_dispatched, _requested, _limitReason) = (0, 0, null);
        }

        await Step("等待功率下降", () => WaitAsync(
            () => _pcs.IsOnline && Math.Abs(_pcs.GetSnapshot().ActivePowerKw) < 1, "功率没有降下来", ct));
        await Step("停止 PCS", async () =>
        {
            await _pcs.SetRunningAsync(false, ct);
            await WaitAsync(() => _pcs.GetSnapshot().RunState != PcsRunState.Running, "PCS 没有停机", ct);
        });
        await Step("分接触器", async () =>
        {
            if (!_bms.IsOnline)
            {
                throw new IOException("BMS 离线，无法分闸");
            }

            if (!_bms.GetSnapshot().ContactorClosed)
            {
                return;
            }

            await WaitAsync(() => Math.Abs(_bms.GetSnapshot().Current) < SafeOpenCurrent, "仍有电流，不能带载分闸", ct);
            if (await _bms.SendCommandAsync(BmsCommand.OpenContactor, ct) != BmsAckResult.Accepted)
            {
                throw new IOException("BMS 没有执行分闸命令");
            }

            await WaitAsync(() => !_bms.GetSnapshot().ContactorClosed, "等待接触器断开超时", ct);
        });
        lock (_lock)
        {
            (_shutdownIncomplete, _lastShutdown) = (!clean, _time.GetTimestamp());
        }

        return clean;
    }

    private async Task MainLoopAsync()
    {
        using var timer = new PeriodicTimer(TickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    // 主循环负责保护，不能因为一次异常就退出。
                    _logger.LogError(ex, "主循环异常");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Tick()
    {
        var now = _time.GetUtcNow();

        // 停机没做完时不再喂看门狗：万一停机命令一直送不到，PCS 会自己停下来。
        if (State != StationState.Fault || !ShutdownIncomplete)
        {
            _pcs.Beat();
        }

        _bms.CheckTimeout();
        var bms = _bms.IsOnline && _bms.GetSnapshot() is { IsComplete: true } snapshot ? snapshot : null;
        var pcs = _pcs.IsOnline ? _pcs.GetSnapshot() : null;
        _bmsSeen |= _bms.IsOnline;
        _pcsSeen |= _pcs.IsOnline;
        var meter = OnlineMeter();
        _meterSeen |= meter is not null;

        // 首次连上之前不报离线。
        var input = new AlarmInput(bms, pcs, _bms.IsOnline || !_bmsSeen, _pcs.IsOnline || !_pcsSeen,
            State == StationState.Running, _bms.MissingMessages,
            meter is not null || !_meterSeen, Grid.Options.PreventExport ? -meter?.PowerKw : null);
        foreach (var alarm in Alarms.Evaluate(input, now))
        {
            AlarmRaised?.Invoke(alarm);
        }

        AdoptRunningDevice(bms, pcs, meter);
        TriggerProtection();
        CompleteShutdownWhenPossible(bms, pcs);

        // 不在主循环里等待下发结果：PCS 卡住时，告警判定和保护不能跟着停。
        if (State == StationState.Running && bms is not null && _dispatchTask.IsCompleted)
        {
            _dispatchTask = Task.Run(() => DispatchAsync(bms, LoadOf(meter, pcs), now));
        }

        if (bms is not null && IsDue(_lastSample, now, TimeSpan.FromSeconds(1)))
        {
            _lastSample = now;
            SampleProduced?.Invoke(new EssSample(now, bms.Voltage, bms.Current, bms.Soc, bms.PowerKw, pcs?.ActivePowerKw ?? 0,
                bms.MaxCellMv, bms.MinCellMv, bms.MaxTemperature, bms.MinTemperature, State.ToString(),
                pcs?.ChargedKwh ?? 0, pcs?.DischargedKwh ?? 0, meter?.PowerKw));
        }

        if (bms is not null && IsDue(_lastCellSample, now, CellSampleInterval) && bms.CellsMv.All(c => c > 0))
        {
            _lastCellSample = now;
            CellSampleProduced?.Invoke(new CellSample(now, bms.CellsMv));
        }
    }

    /// <summary>距上次是否已满 interval。时间比上次还早说明系统时钟被回拨，直接算到期，否则要停采很久。</summary>
    private static bool IsDue(DateTimeOffset last, DateTimeOffset now, TimeSpan interval) => now < last || now - last >= interval;

    /// <summary>上位机重启时设备可能还在运行：接管并沿用原来的功率设定，而不是让它突然停机。</summary>
    private void AdoptRunningDevice(BmsSnapshot? bms, PcsSnapshot? pcs, MeterSnapshot? meter)
    {
        if (_adoptChecked || bms is null || pcs is null)
        {
            return;
        }

        // 接了电表就稍等它连上，否则会因为暂时没有电表数据而把功率降到 0。
        if (_meter is not null && meter is null && _time.GetElapsedTime(_openedAt) < MeterAdoptWait)
        {
            return;
        }

        _adoptChecked = true;
        lock (_lock)
        {
            if (_state != StationState.Stopped || pcs.RunState != PcsRunState.Running || !bms.ContactorClosed)
            {
                return;
            }

            _state = StationState.Running;
            _manualPower = _dispatched = pcs.PowerSetpointKw;
        }

        Log("接管", $"设备已在运行，沿用功率设定 {pcs.PowerSetpointKw:0.0} kW");
    }

    private void TriggerProtection()
    {
        if (Alarms.FirstCritical is not { } alarm)
        {
            return;
        }

        lock (_lock)
        {
            if (_state == StationState.Starting)
            {
                _startCts?.Cancel(); // 由启动流程自己负责回退
                return;
            }

            if (_state is not (StationState.Running or StationState.Stopping))
            {
                return;
            }

            _protectionTripped = true;
            if (_state == StationState.Stopping)
            {
                return; // 已经在停机，停完后锁定
            }

            _state = StationState.Stopping;
        }

        Log("保护停机", alarm.Message);
        _protection = Task.Run(() => StopCoreAsync("保护停机", StationState.Fault));
    }

    /// <summary>
    /// 停机时通信中断，命令可能没送到，设备还在运行或没有分闸。通信恢复后自动补完剩下的步骤，不等人来复位。
    /// 只在有事可做时重试：PCS 还在运行，或接触器闭合而电流已经降下来。
    /// </summary>
    private void CompleteShutdownWhenPossible(BmsSnapshot? bms, PcsSnapshot? pcs)
    {
        lock (_lock)
        {
            if (_state != StationState.Fault || !_shutdownIncomplete || !_protection.IsCompleted ||
                _time.GetElapsedTime(_lastShutdown) < ShutdownRetryInterval)
            {
                return;
            }
        }

        if (pcs?.RunState == PcsRunState.Running ||
            (bms is { ContactorClosed: true } && Math.Abs(bms.Current) < SafeOpenCurrent))
        {
            _protection = Task.Run(RetryShutdownAsync);
        }
    }

    private async Task RetryShutdownAsync()
    {
        await _sequence.WaitAsync(_cts.Token);
        try
        {
            if (State == StationState.Fault && ShutdownIncomplete && await ShutdownAsync())
            {
                Log("补停机", "通信恢复后已完成停机");
            }
        }
        finally
        {
            _sequence.Release();
        }
    }

    private async Task DispatchAsync(BmsSnapshot bms, double? loadKw, DateTimeOffset now)
    {
        var requested = Mode == ControlMode.Schedule
            ? Schedule.PowerAt(_time.GetLocalNow().TimeOfDay)
            : ManualPowerKw;
        var limit = Limiter.Limit(requested, bms);
        requested = double.IsFinite(requested) ? requested : 0;
        if (_meter is not null)
        {
            // 在设备限制的基础上再收窄，两者都限制时显示更严的那个原因。
            var grid = Grid.Limit(limit.PowerKw, loadKw, _time.GetElapsedTime(_lastGridLimit));
            _lastGridLimit = _time.GetTimestamp();
            limit = grid.Reason is null ? limit : grid;
        }

        double previous;
        lock (_lock)
        {
            if (_state != StationState.Running)
            {
                return;
            }

            previous = _dispatched;
            (_requested, _limitReason) = (requested, limit.Reason);
        }

        // 有变化立即下发；没变化也每 5 秒重写一次，防止 PCS 重启后丢失设定。
        if (Math.Abs(limit.PowerKw - previous) < 0.05 && !IsDue(_lastWrite, now, TimeSpan.FromSeconds(5)))
        {
            return;
        }

        // 与停机流程互斥，避免停机清零之后又被这里写回旧功率。
        if (!await _sequence.WaitAsync(0))
        {
            return;
        }

        try
        {
            if (State != StationState.Running)
            {
                return;
            }

            await _pcs.SetPowerAsync(limit.PowerKw, _cts.Token);
            _lastWrite = now;
            lock (_lock)
            {
                _dispatched = limit.PowerKw;
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning("下发功率失败：{Message}", ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "下发功率异常");
        }
        finally
        {
            _sequence.Release();
        }
    }

    private async Task WaitAsync(Func<bool> condition, string timeoutMessage, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)StepTimeout.TotalMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException(timeoutMessage);
            }

            await Task.Delay(50, ct);
        }
    }

    private void SetState(StationState state)
    {
        lock (_lock)
        {
            _state = state;
        }
    }

    private void Log(string action, string result)
    {
        _logger.LogInformation("{Action}：{Result}", action, result);
        Operation?.Invoke(new OperationLog(_time.GetUtcNow(), action, result));
    }
}
