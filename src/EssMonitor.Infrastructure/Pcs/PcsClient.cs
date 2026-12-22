using System.Net.Sockets;
using EssMonitor.Core.Models;
using EssMonitor.Protocol.Pcs;
using Microsoft.Extensions.Logging;
using NModbus;

namespace EssMonitor.Infrastructure.Pcs;

/// <summary>
/// PCS 客户端：Modbus TCP 主站，每 200 ms 读一次测量区和控制区，写寄存器实现启停和功率设定。
/// 任何一次读写超时或断开都直接重建连接：Modbus 请求超时后，迟到的应答可能会被当成下一次请求的结果。
/// </summary>
public sealed class PcsClient : IAsyncDisposable
{
    public static readonly TimeSpan OfflineTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);

    private readonly string _host;
    private readonly int _port;
    private readonly byte _unitId;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly ModbusFactory _factory = new();
    private readonly SemaphoreSlim _io = new(1, 1); // NModbus 的 master 不是线程安全的
    private readonly CancellationTokenSource _cts = new();

    private Task? _loop;
    private IModbusMaster? _master;
    private TcpClient? _tcp;
    private volatile PcsSnapshot _snapshot = new();
    private long _lastPoll;
    private long _errors;
    private int _heartbeat;
    private int _heartbeatWritten;
    private long _heartbeatWrittenAt;

    public PcsClient(string host, int port, byte unitId, ILogger logger, TimeProvider? time = null)
    {
        (_host, _port, _unitId, _logger) = (host, port, unitId, logger);
        _time = time ?? TimeProvider.System;
    }

    public string DisplayName => $"{_host}:{_port} #{_unitId}";
    public LinkState State { get; private set; } = LinkState.Disconnected;
    public long Errors => Interlocked.Read(ref _errors);

    public event Action<LinkState>? StateChanged;

    public bool IsOnline
    {
        get
        {
            var last = Interlocked.Read(ref _lastPoll);
            return last != 0 && _time.GetElapsedTime(last) < OfflineTimeout;
        }
    }

    public PcsSnapshot GetSnapshot() => _snapshot;

    public void Open() => _loop ??= Task.Run(ConnectionLoopAsync);

    public Task SetRunningAsync(bool run, CancellationToken ct = default) => WriteAsync(PcsRegisterMap.RunCommand, (ushort)(run ? 1 : 0), ct);

    public Task SetPowerAsync(double kw, CancellationToken ct = default) =>
        WriteAsync(PcsRegisterMap.PowerSetpoint, PcsRegisterMap.EncodeSetpoint(kw), ct);

    public Task SetWatchdogAsync(TimeSpan timeout, CancellationToken ct = default) =>
        WriteAsync(PcsRegisterMap.WatchdogTimeout, (ushort)Math.Clamp(timeout.TotalSeconds, 0, ushort.MaxValue), ct);

    /// <summary>
    /// 由控制主循环每个周期调用，表示控制逻辑还活着；实际由轮询循环每秒写一次寄存器。
    /// 这样不只是进程退出，主循环卡死也会让 PCS 的看门狗动作。
    /// </summary>
    public void Beat() => Interlocked.Increment(ref _heartbeat);

    public Task ResetFaultAsync(CancellationToken ct = default) => WriteAsync(PcsRegisterMap.FaultReset, 1, ct);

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

        SetState(LinkState.Disconnected);
        _cts.Dispose();
    }

    private async Task WriteAsync(ushort address, ushort value, CancellationToken ct)
    {
        await _io.WaitAsync(ct);
        try
        {
            var master = _master ?? throw new IOException("PCS 未连接");
            await master.WriteSingleRegisterAsync(_unitId, address, value);
        }
        catch (SlaveException ex)
        {
            throw new IOException($"PCS 拒绝写寄存器 {address}：{ex.Message}", ex);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or TimeoutException or InvalidOperationException)
        {
            _tcp?.Close();
            throw new IOException($"写 PCS 寄存器失败：{ex.Message}", ex);
        }
        catch (IOException)
        {
            _tcp?.Close();
            throw;
        }
        finally
        {
            _io.Release();
        }
    }

    private async Task ConnectionLoopAsync()
    {
        var ct = _cts.Token;
        var backoff = TimeSpan.FromSeconds(1);
        SetState(LinkState.Connecting);

        while (!ct.IsCancellationRequested)
        {
            using var tcp = new TcpClient { NoDelay = true, ReceiveTimeout = 1000, SendTimeout = 1000 };
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await tcp.ConnectAsync(_host, _port, timeout.Token);
                }

                var master = _factory.CreateMaster(tcp);
                master.Transport.ReadTimeout = 1000;
                master.Transport.WriteTimeout = 1000;
                master.Transport.Retries = 0;
                await SetMasterAsync(master, tcp);
                SetState(LinkState.Connected);
                backoff = TimeSpan.FromSeconds(1);

                using var timer = new PeriodicTimer(PollInterval);
                do
                {
                    await PollAsync(master, ct);
                }
                while (await timer.WaitForNextTickAsync(ct));
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           or TimeoutException or InvalidOperationException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _errors);
                    _logger.LogWarning("PCS 连接失败或断开：{Message}", ex.Message);
                }
            }
            finally
            {
                await SetMasterAsync(null, null);
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            SetState(LinkState.Reconnecting);
            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private async Task PollAsync(IModbusMaster master, CancellationToken ct)
    {
        await _io.WaitAsync(ct);
        try
        {
            var measurements = await master.ReadHoldingRegistersAsync(_unitId, PcsRegisterMap.MeasurementStart, PcsRegisterMap.MeasurementLength);
            var control = await master.ReadHoldingRegistersAsync(_unitId, PcsRegisterMap.ControlStart, PcsRegisterMap.ControlLength);
            var beat = Volatile.Read(ref _heartbeat);
            if (beat != _heartbeatWritten && _time.GetElapsedTime(_heartbeatWrittenAt) >= HeartbeatInterval)
            {
                await master.WriteSingleRegisterAsync(_unitId, PcsRegisterMap.Heartbeat, unchecked((ushort)beat));
                (_heartbeatWritten, _heartbeatWrittenAt) = (beat, _time.GetTimestamp());
            }

            _snapshot = PcsRegisterMap.DecodeMeasurements(measurements, control[1], _time.GetUtcNow());
            Interlocked.Exchange(ref _lastPoll, _time.GetTimestamp());
        }
        catch (SlaveException ex)
        {
            // 从站返回异常码，连接本身没问题，下个周期再读。
            Interlocked.Increment(ref _errors);
            _logger.LogWarning("PCS 异常响应：{Message}", ex.Message);
        }
        finally
        {
            _io.Release();
        }
    }

    private async Task SetMasterAsync(IModbusMaster? master, TcpClient? tcp)
    {
        await _io.WaitAsync(CancellationToken.None);
        if (master is null)
        {
            _master?.Dispose();
        }

        (_master, _tcp) = (master, tcp);
        _io.Release();
    }

    private void SetState(LinkState state)
    {
        if (State != state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }
    }
}
