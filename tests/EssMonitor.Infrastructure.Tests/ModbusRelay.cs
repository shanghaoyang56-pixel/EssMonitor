using System.Net;
using System.Net.Sockets;

namespace EssMonitor.Infrastructure.Tests;

/// <summary>放在上位机和模拟设备（PCS 或电表）之间的 TCP 转发，用来制造网络中断和写失败，设备本身不受影响。</summary>
public sealed class ModbusRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly int _targetPort;
    private readonly Task _loop;
    private volatile TcpClient? _current;
    private volatile bool _cut;

    public ModbusRelay(int targetPort)
    {
        _targetPort = targetPort;
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>为 true 时停机命令到不了 PCS（相当于 PCS 拒绝远程停机），其他读写正常。</summary>
    public volatile bool BlockStopCommand;

    public void Cut()
    {
        _cut = true;
        _current?.Close();
    }

    public void Restore() => _cut = false;

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        _current?.Close();
        await _loop;
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                if (_cut)
                {
                    continue;
                }

                using var server = new TcpClient();
                await server.ConnectAsync(IPAddress.Loopback, _targetPort, _cts.Token);
                (client.NoDelay, server.NoDelay) = (true, true);
                _current = client;
                await Task.WhenAny(
                    PumpAsync(client.GetStream(), server.GetStream(), toPcs: true),
                    PumpAsync(server.GetStream(), client.GetStream(), toPcs: false));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException
                                           or ObjectDisposedException or InvalidOperationException)
            {
                // 连接被切断或测试结束
            }
        }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to, bool toPcs)
    {
        try
        {
            var buffer = new byte[1024];
            while (await from.ReadAsync(buffer, _cts.Token) is > 0 and var read)
            {
                // MBAP 头 7 字节 + 功能码 06 + 地址 100 + 值 0：停机命令。改成写 1，PCS 就不会停。
                if (toPcs && BlockStopCommand && read == 12 && buffer.AsSpan(7, 5).SequenceEqual<byte>([6, 0, 100, 0, 0]))
                {
                    buffer[11] = 1;
                }

                await to.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // 连接被切断或测试结束
        }
    }
}
