using NModbus.IO;

namespace EssMonitor.Infrastructure.Tests;

/// <summary>
/// 内存里的 RS485 总线：一端给上位机，一端给模拟器，按波特率计算传输时间，可以制造各种现场故障。
/// 这样不需要真实串口，Windows 和 Linux 上都能跑。
/// </summary>
public sealed class FakeRs485Bus
{
    private readonly int _baudRate;
    private readonly End _slaves;
    private End? _master;
    private int _answers;

    public FakeRs485Bus(int baudRate)
    {
        _baudRate = baudRate;
        _slaves = new End(this, toMaster: true);
    }

    /// <summary>这个从站不应答（断电或断线）。</summary>
    public volatile int SilentUnit = -1;

    /// <summary>每隔多少个应答弄坏一个，0 表示不弄坏。</summary>
    public volatile int CorruptEvery;

    /// <summary>应答推迟多少毫秒；超过上位机的超时，就成了迟到的应答。</summary>
    public volatile int DelayMs;

    /// <summary>USB 转换器被拔掉：已打开的串口出错，也打不开新的。</summary>
    public volatile bool Unplugged;

    /// <summary>上位机打开过几次串口。</summary>
    public int Opened { get; private set; }

    public IStreamResource OpenSlaves() => _slaves;

    public IStreamResource OpenMaster()
    {
        if (Unplugged)
        {
            throw new FileNotFoundException("Could not find file 'COM7'.");
        }

        Opened++;
        return _master = new End(this, toMaster: false);
    }

    private void Transfer(byte[] data, bool toMaster)
    {
        Thread.Sleep((int)Math.Ceiling(data.Length * 11 * 1000.0 / _baudRate));
        if (!toMaster)
        {
            _slaves.Receive(data);
            return;
        }

        if (data[0] == SilentUnit)
        {
            return;
        }

        if (CorruptEvery > 0 && ++_answers % CorruptEvery == 0)
        {
            data[^3] ^= 0x10; // 改数据区，只有 CRC 能发现
        }

        var target = _master;
        if (DelayMs > 0)
        {
            _ = Task.Delay(DelayMs).ContinueWith(_ => target?.Receive(data), TaskScheduler.Default);
        }
        else
        {
            target?.Receive(data);
        }
    }

    private sealed class End(FakeRs485Bus bus, bool toMaster) : IStreamResource
    {
        private readonly Queue<byte> _received = new();
        private bool _closed;

        public int InfiniteTimeout => -1;
        public int ReadTimeout { get; set; } = -1;
        public int WriteTimeout { get; set; } = -1;

        private bool Broken => _closed || (!toMaster && bus.Unplugged);

        public void Receive(byte[] data)
        {
            lock (_received)
            {
                foreach (var b in data)
                {
                    _received.Enqueue(b);
                }

                Monitor.PulseAll(_received);
            }
        }

        public void DiscardInBuffer()
        {
            Check();
            lock (_received)
            {
                _received.Clear();
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            var deadline = Environment.TickCount64 + ReadTimeout;
            lock (_received)
            {
                while (_received.Count == 0)
                {
                    Check();
                    var left = deadline - Environment.TickCount64;
                    if (left <= 0)
                    {
                        throw new TimeoutException();
                    }

                    Monitor.Wait(_received, (int)Math.Min(left, 20));
                }

                var read = Math.Min(count, _received.Count);
                for (var i = 0; i < read; i++)
                {
                    buffer[offset + i] = _received.Dequeue();
                }

                return read;
            }
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            Check();
            bus.Transfer(buffer[offset..(offset + count)], toMaster);
        }

        public void Dispose() => _closed = true;

        // 真实串口关闭后再用，抛的就是 InvalidOperationException。
        private void Check()
        {
            if (Broken)
            {
                throw new InvalidOperationException("The port is closed.");
            }
        }
    }
}
