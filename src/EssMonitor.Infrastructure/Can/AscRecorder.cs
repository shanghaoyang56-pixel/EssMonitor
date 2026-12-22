using System.Text;
using System.Threading.Channels;
using EssMonitor.Protocol.Can;

namespace EssMonitor.Infrastructure.Can;

/// <summary>把总线上的报文录成 ASC 文件。Write 只入队，不阻塞接收线程。</summary>
public sealed class AscRecorder : IAsyncDisposable
{
    private readonly StreamWriter _writer;
    private readonly TimeProvider _time;
    private readonly long _startedAt;
    private readonly Channel<(TimeSpan Elapsed, CanFrame Frame, bool Transmitted)> _queue =
        Channel.CreateUnbounded<(TimeSpan, CanFrame, bool)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _loop;
    private long _count;

    public AscRecorder(string path, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(false));
        _writer.Write(Asc.Header(_time.GetUtcNow()));
        _startedAt = _time.GetTimestamp();
        _loop = Task.Run(WriteLoopAsync);
    }

    /// <summary>已写入的帧数。</summary>
    public long Count => Interlocked.Read(ref _count);

    /// <summary>写文件失败的原因，正常为 null。失败后不再写入，但不影响通信。</summary>
    public string? Error { get; private set; }

    public void Write(CanFrame frame, bool transmitted) =>
        _queue.Writer.TryWrite((_time.GetElapsedTime(_startedAt), frame, transmitted));

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _loop;
        try
        {
            await _writer.WriteAsync(Asc.Footer);
            await _writer.DisposeAsync();
        }
        catch (IOException ex)
        {
            Error ??= ex.Message;
        }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync())
            {
                while (_queue.Reader.TryRead(out var item))
                {
                    await _writer.WriteAsync(Asc.Line(item.Elapsed, item.Frame, item.Transmitted));
                    Interlocked.Increment(ref _count);
                }

                await _writer.FlushAsync();
            }
        }
        catch (IOException ex)
        {
            Error = ex.Message;
            _queue.Writer.TryComplete();
        }
    }
}
