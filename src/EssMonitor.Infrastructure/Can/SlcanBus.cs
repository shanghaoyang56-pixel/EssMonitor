using System.IO.Ports;
using System.Net.Sockets;
using System.Text;
using EssMonitor.Core.Models;
using EssMonitor.Protocol.Can;
using Microsoft.Extensions.Logging;

namespace EssMonitor.Infrastructure.Can;

/// <summary>CAN 总线抽象。换成周立功、PCAN 等厂商 SDK 时，只需要再写一个实现。</summary>
public interface ICanBus : IAsyncDisposable
{
    string DisplayName { get; }
    LinkState State { get; }
    long ParseErrors { get; }

    event Action<LinkState>? StateChanged;

    /// <summary>收到一帧时触发，在接收线程上，不能阻塞。</summary>
    event Action<CanFrame>? FrameReceived;

    /// <summary>发出一帧后触发。</summary>
    event Action<CanFrame>? FrameSent;

    void Open();

    Task SendAsync(CanFrame frame, CancellationToken ct = default);

    /// <summary>主动断开并重连，用于"连接还在但没有数据"的情况。</summary>
    void Reconnect();
}

/// <summary>
/// SLCAN 总线：底层可以是 USB-CAN 适配器的虚拟串口，也可以是 TCP（CAN 转以太网网关或模拟器）。
/// 断线后按 1、2、4… 秒退避重连，上限 10 秒。
/// </summary>
public sealed class SlcanBus : ICanBus
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);

    private readonly Func<CancellationToken, Task<Connection>> _connect;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private volatile Connection? _connection;
    private Task? _loop;
    private long _parseErrors;

    private SlcanBus(string displayName, Func<CancellationToken, Task<Connection>> connect, ILogger logger)
    {
        DisplayName = displayName;
        _connect = connect;
        _logger = logger;
    }

    public string DisplayName { get; }
    public LinkState State { get; private set; } = LinkState.Disconnected;
    public long ParseErrors => Interlocked.Read(ref _parseErrors);

    public event Action<LinkState>? StateChanged;
    public event Action<CanFrame>? FrameReceived;
    public event Action<CanFrame>? FrameSent;

    public static SlcanBus OverTcp(string host, int port, ILogger logger) => new($"{host}:{port}", async ct =>
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(host, port, timeout.Token);
            return new Connection(client.GetStream(), client);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new IOException("连接超时");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }, logger);

    public static SlcanBus OverSerial(string portName, int baudRate, ILogger logger) => new($"{portName} @ {baudRate}", _ =>
    {
        var port = new SerialPort(portName, baudRate) { ReadBufferSize = 64 * 1024, WriteTimeout = 1000 };
        try
        {
            port.Open();
            return Task.FromResult(new Connection(port.BaseStream, port));
        }
        catch
        {
            port.Dispose();
            throw;
        }
    }, logger);

    public void Open() => _loop ??= Task.Run(ConnectionLoopAsync);

    public void Reconnect() => _connection?.Dispose();

    public async Task SendAsync(CanFrame frame, CancellationToken ct = default)
    {
        await WriteAsync(Slcan.Encode(frame), ct);
        FrameSent?.Invoke(frame);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        await _cts.CancelAsync();
        _connection?.Dispose();
        if (_loop is not null)
        {
            await _loop;
        }

        SetState(LinkState.Disconnected);
        _cts.Dispose();
    }

    private async Task WriteAsync(byte[] bytes, CancellationToken ct)
    {
        var connection = _connection ?? throw new IOException("CAN 未连接");
        await _writeLock.WaitAsync(ct);
        try
        {
            await connection.Stream.WriteAsync(bytes, ct);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            throw new IOException("CAN 连接已断开", ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ConnectionLoopAsync()
    {
        var ct = _cts.Token;
        var backoff = TimeSpan.FromSeconds(1);
        SetState(LinkState.Connecting);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var connection = await _connect(ct);
                _connection = connection;

                // 先关再开：适配器可能还停留在上次的打开状态，直接改波特率会被拒绝。
                await WriteAsync(Encoding.ASCII.GetBytes(Slcan.CloseChannel + Slcan.SetBitrate250K + Slcan.OpenChannel), ct);
                SetState(LinkState.Connected);
                backoff = TimeSpan.FromSeconds(1);
                await ReadLoopAsync(connection.Stream, ct);
                _logger.LogWarning("CAN 连接被对端关闭");
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning("CAN 连接失败或断开：{Message}", ex.Message);
                }
            }
            finally
            {
                _connection = null;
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

    private async Task ReadLoopAsync(Stream stream, CancellationToken ct)
    {
        var parser = new SlcanParser();
        var buffer = new byte[4096];
        long reported = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                return;
            }

            foreach (var frame in parser.Append(buffer.AsSpan(0, read)))
            {
                FrameReceived?.Invoke(frame);
            }

            Interlocked.Add(ref _parseErrors, parser.Errors - reported);
            reported = parser.Errors;
        }
    }

    private void SetState(LinkState state)
    {
        if (State != state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }
    }

    private sealed record Connection(Stream Stream, IDisposable Owner) : IDisposable
    {
        public void Dispose() => Owner.Dispose();
    }
}
