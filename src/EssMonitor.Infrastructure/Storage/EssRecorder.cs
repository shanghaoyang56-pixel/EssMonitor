using System.Collections.Concurrent;
using EssMonitor.Core.Models;
using Microsoft.Extensions.Logging;

namespace EssMonitor.Infrastructure.Storage;

/// <summary>
/// 后台写库：Post 只入队，不阻塞调用方；每 2 秒合并写一次事务。
/// 写库失败时数据留在队列里，下次重试；超过上限才丢弃最旧的运行数据，告警和操作记录不丢。
/// </summary>
public sealed class EssRecorder(EssRepository repository, ILogger<EssRecorder> logger) : IAsyncDisposable
{
    private const int MaxPendingSamples = 36_000; // 约 10 小时

    private readonly ConcurrentQueue<EssSample> _samples = new();
    private readonly ConcurrentQueue<AlarmEvent> _alarms = new();
    private readonly ConcurrentQueue<OperationLog> _operations = new();
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private bool _initialized;

    /// <summary>最近一次写库失败的原因，成功后清空。</summary>
    public string? LastError { get; private set; }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    public void Post(EssSample sample)
    {
        _samples.Enqueue(sample);
        while (_samples.Count > MaxPendingSamples)
        {
            _samples.TryDequeue(out _);
        }
    }

    public void Post(AlarmEvent alarm) => _alarms.Enqueue(alarm);

    public void Post(OperationLog operation) => _operations.Enqueue(operation);

    /// <summary>立即写入队列里的数据。查询历史前调用，保证能看到最新记录。</summary>
    public async Task FlushAsync()
    {
        await _flushLock.WaitAsync();
        try
        {
            if (!_initialized)
            {
                await repository.InitializeAsync();
                _initialized = true;
            }

            var (samples, alarms, operations) = (_samples.ToArray(), _alarms.ToArray(), _operations.ToArray());
            if (samples.Length + alarms.Length + operations.Length > 0)
            {
                await repository.WriteAsync(samples, alarms, operations);
                Remove(_samples, samples);
                Remove(_alarms, alarms);
                Remove(_operations, operations);
            }

            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            logger.LogError(ex, "写库失败，稍后重试");
        }
        finally
        {
            _flushLock.Release();
        }
    }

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

        await FlushAsync(); // 退出前写完剩余数据
    }

    /// <summary>移除已经写入的元素。Post 可能已因超限丢掉了队首，所以按引用核对，不能只按数量出队。</summary>
    private static void Remove<T>(ConcurrentQueue<T> queue, T[] written) where T : class
    {
        var set = new HashSet<T>(written, ReferenceEqualityComparer.Instance);
        while (queue.TryPeek(out var head) && set.Contains(head))
        {
            queue.TryDequeue(out _);
        }
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                await FlushAsync();
            }
            while (await timer.WaitForNextTickAsync(_cts.Token));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
