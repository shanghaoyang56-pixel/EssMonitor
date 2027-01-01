using System.Net.Sockets;
using NModbus;

namespace EssMonitor.Infrastructure.Modbus;

/// <summary>
/// 到 Modbus 设备的通道。TCP 每台设备一条；RS485 是一条总线，几台设备共用一个对象，靠 <see cref="Gate"/> 轮流收发。
/// </summary>
public abstract class ModbusLink
{
    private int _users;

    /// <summary>收发必须独占：NModbus 的 master 不是线程安全的，RS485 总线同一时刻也只能有一问一答。</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>显示用，如 192.168.1.10:502 或 COM5 @ 9600。</summary>
    public abstract string Name { get; }

    /// <summary>一次收发失败后能不能直接重发。TCP 不行：迟到的应答会被当成下一次请求的结果，只能重建连接。</summary>
    public abstract bool CanResend { get; }

    /// <summary>取得可用的 master，需要时建立或重建连接。调用前不能占用 <see cref="Gate"/>。</summary>
    public abstract Task<IModbusMaster> ConnectAsync(CancellationToken ct);

    /// <summary>收发失败后调用，调用前要占用 <see cref="Gate"/>。</summary>
    public abstract void Fail();

    /// <summary>设备开始使用通道。</summary>
    public void Attach() => Interlocked.Increment(ref _users);

    /// <summary>设备不再使用通道；最后一台离开时关闭。</summary>
    public async Task DetachAsync()
    {
        if (Interlocked.Decrement(ref _users) > 0)
        {
            return;
        }

        await Gate.WaitAsync();
        try
        {
            Close();
        }
        finally
        {
            Gate.Release();
        }
    }

    protected abstract void Close();

    /// <summary>设备回“忙”时 NModbus 默认无限重试，会一直占住通道，连停机指令都发不出去，所以要限制次数。</summary>
    protected static T Configure<T>(T master) where T : IModbusMaster
    {
        master.Transport.Retries = 0;
        master.Transport.SlaveBusyUsesRetryCount = true;
        return master;
    }
}

/// <summary>Modbus TCP：一台设备一条连接，出错就关掉重连。</summary>
public sealed class TcpModbusLink(string host, int port) : ModbusLink
{
    private TcpClient? _tcp;
    private IModbusMaster? _master;

    public override string Name => $"{host}:{port}";

    public override bool CanResend => false;

    public override async Task<IModbusMaster> ConnectAsync(CancellationToken ct)
    {
        Close();
        var tcp = new TcpClient { NoDelay = true, ReceiveTimeout = 1000, SendTimeout = 1000 };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(host, port, timeout.Token);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        var master = Configure(new ModbusFactory().CreateMaster(tcp));
        master.Transport.ReadTimeout = 1000;
        master.Transport.WriteTimeout = 1000;
        (_tcp, _master) = (tcp, master);
        return master;
    }

    /// <summary>只关连接，不释放 master：轮询循环可能还拿着它，释放后再用会抛空引用。</summary>
    public override void Fail() => _tcp?.Close();

    protected override void Close()
    {
        _master?.Dispose();
        _tcp?.Dispose();
        (_master, _tcp) = (null, null);
    }
}
