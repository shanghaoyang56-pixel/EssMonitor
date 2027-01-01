using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Modbus;
using EssMonitor.Protocol.Pcs;
using Microsoft.Extensions.Logging;
using NModbus;

namespace EssMonitor.Infrastructure.Pcs;

/// <summary>PCS 客户端：读测量区和控制区，写寄存器实现启停和功率设定。</summary>
public sealed class PcsClient(string host, int port, byte unitId, ILogger logger, TimeProvider? time = null, PcsRegisterMap? map = null)
    : ModbusDevice("PCS", host, port, unitId, logger, time)
{
    private readonly PcsRegisterMap _map = map ?? PcsRegisterMap.BuiltIn;

    private static readonly TimeSpan MaxHeartbeatInterval = TimeSpan.FromSeconds(1);

    private volatile PcsSnapshot _snapshot = new();
    private int _heartbeat;
    private int _heartbeatWritten;
    private long _heartbeatWrittenAt;

    public PcsSnapshot GetSnapshot() => _snapshot;

    /// <summary>PCS 有没有心跳看门狗；没有的话，上位机消失后设备会一直按最后的功率运行。</summary>
    public bool HasWatchdog => _map.HasWatchdog;

    public Task SetRunningAsync(bool run, CancellationToken ct = default) =>
        WriteAsync(PcsRegisterMap.RunCommand, run ? _map.StartValue : _map.StopValue, ct);

    public Task SetPowerAsync(double kw, CancellationToken ct = default) =>
        WriteAsync(PcsRegisterMap.PowerSetpoint, kw, ct, towardZero: true);

    /// <summary>写看门狗时限；寄存器表没有这一项时不做任何事。</summary>
    public Task SetWatchdogAsync(TimeSpan timeout, CancellationToken ct = default) =>
        _map.Points.ContainsKey(PcsRegisterMap.WatchdogTimeout)
            ? WriteAsync(PcsRegisterMap.WatchdogTimeout, timeout.TotalSeconds, ct)
            : Task.CompletedTask;

    /// <summary>
    /// 由控制主循环每个周期调用，表示控制逻辑还活着；实际由轮询循环写寄存器。
    /// 这样不只是进程退出，主循环卡死也会让 PCS 的看门狗动作。
    /// </summary>
    public void Beat() => Interlocked.Increment(ref _heartbeat);

    public Task ResetFaultAsync(CancellationToken ct = default) =>
        _map.Points.ContainsKey(PcsRegisterMap.FaultReset)
            ? WriteAsync(PcsRegisterMap.FaultReset, _map.ResetValue, ct)
            : throw new IOException("PCS 寄存器表没有 FaultReset，请在 PCS 上就地复位");

    /// <summary>
    /// 心跳间隔取 PCS 当前看门狗时限的 1/4，最长 1 秒。固定 1 秒的话，时限设得短时卡顿或重连一次就会误停机。
    /// </summary>
    private static TimeSpan HeartbeatInterval(double watchdogSeconds) =>
        TimeSpan.FromSeconds(watchdogSeconds > 0 ? Math.Min(watchdogSeconds / 4, MaxHeartbeatInterval.TotalSeconds) : MaxHeartbeatInterval.TotalSeconds);

    private Task WriteAsync(string point, double value, CancellationToken ct, bool towardZero = false) =>
        WriteAsync(_map.Points[point].Address, _map.Points[point].Encode(value, towardZero), _map.WriteFunction == 16, ct);

    protected override async Task ReadAsync(IModbusMaster master)
    {
        var measurements = await ReadBlocksAsync(master, _map.ReadFunction, _map.MeasurementBlocks);
        var control = await ReadBlocksAsync(master, 3, _map.ControlBlocks);
        var beat = Volatile.Read(ref _heartbeat);
        var timeout = _map.Points.TryGetValue(PcsRegisterMap.WatchdogTimeout, out var t) ? t.Decode(control) : 0;
        if (_map.HasWatchdog && beat != _heartbeatWritten && Time.GetElapsedTime(_heartbeatWrittenAt) >= HeartbeatInterval(timeout))
        {
            await WriteAsync(master, _map.Points[PcsRegisterMap.Heartbeat].Address, _map.EncodeHeartbeat(beat), _map.WriteFunction == 16);
            (_heartbeatWritten, _heartbeatWrittenAt) = (beat, Time.GetTimestamp());
        }

        _snapshot = _map.Decode(measurements, control, Time.GetUtcNow());
    }
}
