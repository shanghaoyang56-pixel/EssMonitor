using System.IO.Ports;
using NModbus;
using NModbus.IO;
using NModbus.Serial;

namespace EssMonitor.Infrastructure.Modbus;

/// <summary>串口参数，要和设备上设的一致。</summary>
public sealed record SerialLine
{
    public string Port { get; init; } = "COM4";
    public int BaudRate { get; init; } = 9600;
    public Parity Parity { get; init; } = Parity.None;

    /// <summary>1 或 2。</summary>
    public int StopBits { get; init; } = 1;

    public string? Validate(string device) =>
        string.IsNullOrWhiteSpace(Port) ? $"{device}的串口不能为空"
        : BaudRate is < 1200 or > 921600 ? $"{device}的波特率应在 1200–921600 之间"
        : !Enum.IsDefined(Parity) ? $"{device}的校验位不正确"
        : StopBits is not (1 or 2) ? $"{device}的停止位应为 1 或 2"
        : null;
}

/// <summary>
/// RS485 总线上的 Modbus RTU。几台设备共用一个串口，所以一台没应答时不能关串口，否则会连累其他设备；
/// 只有串口本身出错，或者很久没收到任何字节（比如 USB 转换器被拔掉后又插上）才重新打开。
/// </summary>
/// <param name="name">显示用的名字。</param>
/// <param name="baudRate">用来计算帧间隔。</param>
/// <param name="open">打开串口。测试里换成内存里的假总线。</param>
public sealed class RtuModbusLink(string name, int baudRate, Func<IStreamResource> open) : ModbusLink
{
    private static readonly TimeSpan ReopenAfter = TimeSpan.FromSeconds(3);

    private RtuPort? _port;
    private IModbusMaster? _master;

    public override string Name => name;

    public override bool CanResend => true;

    public static RtuModbusLink OverSerial(SerialLine line) => new($"{line.Port} @ {line.BaudRate}", line.BaudRate, () =>
    {
        var port = new SerialPort(line.Port.Trim(), line.BaudRate, line.Parity, 8, line.StopBits == 2 ? StopBits.Two : StopBits.One);
        try
        {
            port.Open();
            return new SerialPortAdapter(port);
        }
        catch
        {
            port.Dispose();
            throw;
        }
    });

    public override async Task<IModbusMaster> ConnectAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (_master is not null && _port is { IsBroken: false } && _port.SinceReceived < ReopenAfter)
            {
                return _master;
            }

            Close();
            try
            {
                _port = new RtuPort(open(), baudRate);
            }
            catch (Exception ex)
            {
                // 端口不存在、被占用、不支持这个波特率……各种异常类型都有，对用户来说都是串口打不开。
                throw new IOException($"打开串口 {name} 失败：{ex.Message}", ex);
            }

            _master = Configure(new ModbusFactory().CreateRtuMaster(_port));
            _master.Transport.ReadTimeout = 500; // 一台设备没应答时其他设备都得等，所以比 TCP 短
            _master.Transport.WriteTimeout = 1000;
            return _master;
        }
        finally
        {
            Gate.Release();
        }
    }

    public override void Fail() => _port?.MarkDirty();

    protected override void Close()
    {
        // 不释放 master：别的设备可能还拿着它，释放后再用会抛空引用；关掉串口后再用则是普通的 IOException。
        _port?.Dispose();
        (_port, _master) = (null, null);
    }
}

/// <summary>给串口加上 RTU 的时序要求：两帧之间留出静默；出错后等总线安静下来，丢掉迟到的应答再发。</summary>
internal sealed class RtuPort : IStreamResource
{
    private const int BitsPerChar = 11;
    private const int MaxFrame = 256;

    private readonly IStreamResource _inner;
    private readonly TimeSpan _frameGap;
    private readonly TimeSpan _drainTime;
    private readonly TimeProvider _time = TimeProvider.System;
    private long _lastActivity;
    private long _lastReceived;
    private bool _dirty;

    public RtuPort(IStreamResource inner, int baudRate)
    {
        _inner = inner;
        // 规范要求至少 3.5 个字符的静默，19200 以上固定为 1.75 ms。
        _frameGap = TimeSpan.FromMilliseconds(Math.Max(1.75, 3.5 * BitsPerChar * 1000 / baudRate));
        _drainTime = TimeSpan.FromMilliseconds(Math.Max(50, MaxFrame * BitsPerChar * 1000.0 / baudRate));
        _lastActivity = _lastReceived = _time.GetTimestamp();
    }

    /// <summary>串口本身出错或已关闭，需要重新打开。</summary>
    public bool IsBroken { get; private set; }

    public TimeSpan SinceReceived => _time.GetElapsedTime(_lastReceived);

    public int InfiniteTimeout => _inner.InfiniteTimeout;

    public int ReadTimeout { get => _inner.ReadTimeout; set => _inner.ReadTimeout = value; }

    public int WriteTimeout { get => _inner.WriteTimeout; set => _inner.WriteTimeout = value; }

    public void MarkDirty() => _dirty = true;

    public void DiscardInBuffer() => Guard(() =>
    {
        _inner.DiscardInBuffer();
        return 0;
    });

    public int Read(byte[] buffer, int offset, int count)
    {
        var read = Guard(() => _inner.Read(buffer, offset, count));
        _lastActivity = _lastReceived = _time.GetTimestamp();
        return read;
    }

    public void Write(byte[] buffer, int offset, int count) => Guard(() =>
    {
        var wait = _dirty ? _drainTime : _frameGap - _time.GetElapsedTime(_lastActivity);
        if (wait > TimeSpan.Zero)
        {
            Thread.Sleep((int)Math.Ceiling(wait.TotalMilliseconds));
        }

        _inner.DiscardInBuffer();
        _dirty = false;
        _inner.Write(buffer, offset, count);
        _lastActivity = _time.GetTimestamp();
        return 0;
    });

    public void Dispose()
    {
        IsBroken = true;
        try
        {
            _inner.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // USB 转换器已经被拔掉时，关闭也会报错
        }
    }

    private T Guard<T>(Func<T> action)
    {
        if (IsBroken)
        {
            throw new IOException("串口已关闭");
        }

        try
        {
            return action();
        }
        catch (TimeoutException)
        {
            _dirty = true;
            throw;
        }
        catch (Exception ex)
        {
            IsBroken = true;
            throw new IOException($"串口出错：{ex.Message}", ex);
        }
    }
}
