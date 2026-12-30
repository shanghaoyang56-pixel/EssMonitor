using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Modbus;
using EssMonitor.Protocol.Pcs;
using Microsoft.Extensions.Logging;
using NModbus;

namespace EssMonitor.Infrastructure.Pcs;

/// <summary>PCS 客户端：读测量区和控制区，写寄存器实现启停和功率设定。</summary>
public sealed class PcsClient(string host, int port, byte unitId, ILogger logger, TimeProvider? time = null)
    : ModbusDevice("PCS", host, port, unitId, logger, time)
{
    private static readonly TimeSpan MaxHeartbeatInterval = TimeSpan.FromSeconds(1);

    private volatile PcsSnapshot _snapshot = new();
    private int _heartbeat;
    private int _heartbeatWritten;
    private long _heartbeatWrittenAt;

    public PcsSnapshot GetSnapshot() => _snapshot;

    public Task SetRunningAsync(bool run, CancellationToken ct = default) => WriteAsync(PcsRegisterMap.RunCommand, (ushort)(run ? 1 : 0), ct);

    public Task SetPowerAsync(double kw, CancellationToken ct = default) =>
        WriteAsync(PcsRegisterMap.PowerSetpoint, PcsRegisterMap.EncodeSetpoint(kw), ct);

    public Task SetWatchdogAsync(TimeSpan timeout, CancellationToken ct = default) =>
        WriteAsync(PcsRegisterMap.WatchdogTimeout, (ushort)Math.Clamp(timeout.TotalSeconds, 0, ushort.MaxValue), ct);

    /// <summary>
    /// 由控制主循环每个周期调用，表示控制逻辑还活着；实际由轮询循环写寄存器。
    /// 这样不只是进程退出，主循环卡死也会让 PCS 的看门狗动作。
    /// </summary>
    public void Beat() => Interlocked.Increment(ref _heartbeat);

    public Task ResetFaultAsync(CancellationToken ct = default) => WriteAsync(PcsRegisterMap.FaultReset, 1, ct);

    /// <summary>
    /// 心跳间隔取 PCS 当前看门狗时限的 1/4，最长 1 秒。固定 1 秒的话，时限设得短时卡顿或重连一次就会误停机。
    /// </summary>
    private static TimeSpan HeartbeatInterval(ushort watchdogSeconds)
    {
        var quarter = TimeSpan.FromSeconds(watchdogSeconds / 4.0);
        return watchdogSeconds > 0 && quarter < MaxHeartbeatInterval ? quarter : MaxHeartbeatInterval;
    }

    protected override async Task ReadAsync(IModbusMaster master)
    {
        var measurements = await master.ReadHoldingRegistersAsync(UnitId, PcsRegisterMap.MeasurementStart, PcsRegisterMap.MeasurementLength);
        var control = await master.ReadHoldingRegistersAsync(UnitId, PcsRegisterMap.ControlStart, PcsRegisterMap.ControlLength);
        var beat = Volatile.Read(ref _heartbeat);
        if (beat != _heartbeatWritten && Time.GetElapsedTime(_heartbeatWrittenAt) >= HeartbeatInterval(control[4]))
        {
            await master.WriteSingleRegisterAsync(UnitId, PcsRegisterMap.Heartbeat, unchecked((ushort)beat));
            (_heartbeatWritten, _heartbeatWrittenAt) = (beat, Time.GetTimestamp());
        }

        _snapshot = PcsRegisterMap.DecodeMeasurements(measurements, control[1], Time.GetUtcNow());
    }
}
