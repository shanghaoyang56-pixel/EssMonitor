using System.Net.Sockets;
using EssMonitor.Core.Models;
using EssMonitor.Protocol.Modbus;
using Microsoft.Extensions.Logging;
using NModbus;

namespace EssMonitor.Infrastructure.Modbus;

/// <summary>
/// Modbus TCP 主站的公共部分：每 200 ms 轮询一次，断线后 0.2 秒重连，再失败按 0.4、0.8… 秒退避，上限 10 秒。
/// 第一次重连要快：等得太久，PCS 会因为收不到心跳而触发看门狗。
/// 任何一次读写超时或断开都直接重建连接：Modbus 请求超时后，迟到的应答可能会被当成下一次请求的结果。
/// </summary>
public abstract class ModbusDevice(string name, string host, int port, byte unitId, ILogger logger, TimeProvider? time) : IAsyncDisposable
{
    public static readonly TimeSpan OfflineTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);

    private readonly ModbusFactory _factory = new();
    private readonly SemaphoreSlim _io = new(1, 1); // NModbus 的 master 不是线程安全的
    private readonly CancellationTokenSource _cts = new();

    private Task? _loop;
    private IModbusMaster? _master;
    private TcpClient? _tcp;
    private long _lastPoll;
    private long _errors;
    private volatile string? _problem;

    public string DisplayName => $"{host}:{port} #{unitId}";
    public LinkState State { get; private set; } = LinkState.Disconnected;
    public long Errors => Interlocked.Read(ref _errors);

    /// <summary>连接正常但读不到有效数据的原因，多半是寄存器表和设备不符；正常时为 null。</summary>
    public string? Problem => _problem;

    public event Action<LinkState>? StateChanged;

    public bool IsOnline
    {
        get
        {
            var last = Interlocked.Read(ref _lastPoll);
            return last != 0 && Time.GetElapsedTime(last) < OfflineTimeout;
        }
    }

    protected TimeProvider Time { get; } = time ?? TimeProvider.System;

    protected byte UnitId => unitId;

    public void Open() => _loop ??= Task.Run(ConnectionLoopAsync);

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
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

    /// <summary>读一轮数据并更新快照。已独占连接，直接用 master 读写即可。</summary>
    protected abstract Task ReadAsync(IModbusMaster master);

    /// <summary>读若干段连续寄存器，返回 地址 → 值。</summary>
    protected async Task<Dictionary<int, ushort>> ReadBlocksAsync(IModbusMaster master, int function, IEnumerable<RegisterBlock> blocks)
    {
        var registers = new Dictionary<int, ushort>();
        foreach (var (start, count) in blocks)
        {
            try
            {
                var values = function == 4
                    ? await master.ReadInputRegistersAsync(unitId, start, count)
                    : await master.ReadHoldingRegistersAsync(unitId, start, count);
                for (var i = 0; i < values.Length; i++)
                {
                    registers[start + i] = values[i];
                }
            }
            catch (SlaveException ex)
            {
                throw new InvalidDataException($"设备拒绝读寄存器 {start}–{start + count - 1}（功能码 {function}，异常码 {ex.SlaveExceptionCode}）", ex);
            }
        }

        return registers;
    }

    /// <param name="multiple">用功能码 16 写；超过一个寄存器时总是用 16。</param>
    protected async Task WriteAsync(ushort address, ushort[] values, bool multiple, CancellationToken ct)
    {
        await _io.WaitAsync(ct);
        try
        {
            var master = _master ?? throw new IOException($"{name} 未连接");
            await WriteAsync(master, address, values, multiple);
        }
        catch (SlaveException ex)
        {
            throw new IOException($"{name} 拒绝写寄存器 {address}：{ex.Message}", ex);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or TimeoutException or InvalidOperationException)
        {
            _tcp?.Close();
            throw new IOException($"写 {name} 寄存器失败：{ex.Message}", ex);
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

    /// <summary>已独占连接时（ReadAsync 里）用的写法。</summary>
    protected Task WriteAsync(IModbusMaster master, ushort address, ushort[] values, bool multiple) =>
        multiple || values.Length > 1
            ? master.WriteMultipleRegistersAsync(unitId, address, values)
            : master.WriteSingleRegisterAsync(unitId, address, values[0]);

    private async Task ConnectionLoopAsync()
    {
        var ct = _cts.Token;
        var backoff = MinBackoff;
        SetState(LinkState.Connecting);

        while (!ct.IsCancellationRequested)
        {
            using var tcp = new TcpClient { NoDelay = true, ReceiveTimeout = 1000, SendTimeout = 1000 };
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await tcp.ConnectAsync(host, port, timeout.Token);
                }

                var master = _factory.CreateMaster(tcp);
                master.Transport.ReadTimeout = 1000;
                master.Transport.WriteTimeout = 1000;
                master.Transport.Retries = 0;
                await SetMasterAsync(master, tcp);
                SetState(LinkState.Connected);

                using var timer = new PeriodicTimer(PollInterval);
                do
                {
                    await PollAsync(master, ct);
                    backoff = MinBackoff; // 真正通信成功才重置，否则对端一连上就断开时会变成高频重连
                }
                while (await timer.WaitForNextTickAsync(ct));
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           or TimeoutException or InvalidOperationException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _errors);
                    _problem = null; // 已经是连接问题，不再显示之前的数据问题
                    logger.LogWarning("{Device} 连接失败或断开：{Message}", name, ex.Message);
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
            await ReadAsync(master);
            Interlocked.Exchange(ref _lastPoll, Time.GetTimestamp());
            _problem = null;
        }
        catch (Exception ex) when (ex is SlaveException or InvalidDataException)
        {
            // 从站返回异常码，或数据和寄存器表对不上。连接本身没问题，下个周期再读；同样的问题只记一次，避免刷屏。
            Interlocked.Increment(ref _errors);
            if (_problem != ex.Message)
            {
                _problem = ex.Message;
                logger.LogWarning("{Device} 数据无效：{Message}", name, ex.Message);
            }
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
