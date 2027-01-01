using System.Net.Sockets;
using EssMonitor.Core.Models;
using EssMonitor.Protocol.Modbus;
using Microsoft.Extensions.Logging;
using NModbus;

namespace EssMonitor.Infrastructure.Modbus;

/// <summary>
/// Modbus 主站的公共部分，TCP 和 RS485 都用它：每 200 ms 轮询一次，断线后 0.2 秒重连，再失败按 0.4、0.8… 秒退避，上限 10 秒。
/// 第一次重连要快：等得太久，PCS 会因为收不到心跳而触发看门狗。
/// </summary>
public abstract class ModbusDevice(string name, ModbusLink link, byte unitId, ILogger logger, TimeProvider? time) : IAsyncDisposable
{
    public static readonly TimeSpan OfflineTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _cts = new();

    private Task? _loop;
    private IModbusMaster? _master;
    private long _lastPoll;
    private long _errors;
    private volatile string? _problem;

    public string DisplayName => $"{link.Name} #{unitId}";
    public LinkState State { get; private set; } = LinkState.Disconnected;
    public long Errors => Interlocked.Read(ref _errors);

    /// <summary>连接正常但读不到有效数据的原因（多半是寄存器表和设备不符），或者串口打不开的原因；其他情况为 null。</summary>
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

    public void Open()
    {
        if (_loop is null)
        {
            link.Attach();
            _loop = Task.Run(ConnectionLoopAsync);
        }
    }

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
            await link.DetachAsync();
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
                    ? await SendAsync(() => master.ReadInputRegistersAsync(unitId, start, count))
                    : await SendAsync(() => master.ReadHoldingRegistersAsync(unitId, start, count));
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
        await link.Gate.WaitAsync(ct);
        try
        {
            var master = _master ?? throw new IOException($"{name} 未连接");
            await WriteAsync(master, address, values, multiple);
        }
        catch (SlaveException ex)
        {
            throw new IOException($"{name} 拒绝写寄存器 {address}：{ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
        {
            if (_master is not null)
            {
                link.Fail();
            }

            throw ex as IOException ?? new IOException($"写 {name} 寄存器失败：{ex.Message}", ex);
        }
        finally
        {
            link.Gate.Release();
        }
    }

    /// <summary>已独占连接时（ReadAsync 里）用的写法。</summary>
    protected Task WriteAsync(IModbusMaster master, ushort address, ushort[] values, bool multiple) =>
        SendAsync(async () =>
        {
            await (multiple || values.Length > 1
                ? master.WriteMultipleRegistersAsync(unitId, address, values)
                : master.WriteSingleRegisterAsync(unitId, address, values[0]));
            return 0;
        });

    /// <summary>
    /// 一问一答。RS485 受干扰时偶尔会丢字节或校验错，这里重发一次；读和写都是对固定地址的，重发没有副作用。
    /// 已经离线的设备不重发，免得占用总线时间，拖慢同一条线上的其他设备。
    /// </summary>
    private async Task<T> SendAsync<T>(Func<Task<T>> request)
    {
        for (var resend = link.CanResend && IsOnline; ; resend = false)
        {
            try
            {
                return await request();
            }
            catch (Exception ex) when (ex is not SlaveException)
            {
                if (resend)
                {
                    Interlocked.Increment(ref _errors);
                    link.Fail();
                    continue;
                }

                // 应答错乱时 NModbus 会抛出 FormatException、NotImplementedException 等，统一成通信错误，由外层重连。
                if (ex is IOException or SocketException or TimeoutException)
                {
                    throw;
                }

                throw new IOException($"应答无法解析：{ex.Message}", ex);
            }
        }
    }

    private async Task ConnectionLoopAsync()
    {
        var ct = _cts.Token;
        var backoff = MinBackoff;
        SetState(LinkState.Connecting);

        while (!ct.IsCancellationRequested)
        {
            var connected = false;
            try
            {
                var master = await link.ConnectAsync(ct);
                await SetMasterAsync(master);
                connected = true;
                SetState(LinkState.Connected);

                using var timer = new PeriodicTimer(PollInterval);
                do
                {
                    await PollAsync(master, ct);
                    backoff = MinBackoff; // 真正通信成功才重置，否则对端一连上就断开时会变成高频重连
                }
                while (await timer.WaitForNextTickAsync(ct));
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _errors);
                    // 已经是连接问题，不再显示之前的数据问题；串口打不开多半是设置错了，要告诉用户。
                    _problem = !connected && ex is IOException ? ex.Message : null;
                    logger.LogWarning("{Device} 连接失败或断开：{Message}", name, ex.Message);
                }
            }
            finally
            {
                await EndConnectionAsync(connected);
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
        await link.Gate.WaitAsync(ct);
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
            link.Gate.Release();
        }
    }

    private async Task SetMasterAsync(IModbusMaster master)
    {
        await link.Gate.WaitAsync(CancellationToken.None);
        _master = master;
        link.Gate.Release();
    }

    /// <summary>
    /// 本轮轮询结束。TCP 连接已经作废；串口则还开着，保留 master，
    /// 这样轮询在退避等待时，停机之类的命令仍然可以立即发出，不用等最长 10 秒。
    /// </summary>
    private async Task EndConnectionAsync(bool connected)
    {
        await link.Gate.WaitAsync(CancellationToken.None);
        if (connected)
        {
            link.Fail();
        }

        if (!connected || !link.CanResend)
        {
            _master = null;
        }

        link.Gate.Release();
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
