using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using EssMonitor.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;

namespace EssMonitor.Infrastructure.Cloud;

public sealed record MqttOptions
{
    public bool Enabled { get; init; }
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 1883;
    public bool UseTls { get; init; }
    public string UserName { get; init; } = "";

    /// <summary>主题前缀为 ess/{StationId}/。</summary>
    public string StationId { get; init; } = "ess-001";

    public int IntervalSeconds { get; init; } = 5;
}

/// <summary>
/// 通过 MQTT 向云平台上报运行数据和告警，只上报、不接受远程控制。
/// 消息先写入本地队列，QoS 1 发送并收到确认后才删除；断网期间持续缓存，恢复后按原来的顺序补传。
/// QoS 1 可能重复投递，云端用 站号 + 时间戳（告警再加代码）去重。
/// </summary>
public sealed class MqttUplink : IAsyncDisposable
{
    private const int BatchSize = 200;
    private const int MaxInMemory = 10_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly MqttOptions _options;
    private readonly string? _password;
    private readonly MqttOutbox _outbox;
    private readonly ILogger _logger;
    private readonly ConcurrentQueue<OutboxMessage> _incoming = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly IMqttClient _client = new MqttFactory().CreateMqttClient();
    private Task? _loop;
    private DateTimeOffset _lastTelemetry;
    private long _sent;
    private long _pending;

    public MqttUplink(MqttOptions options, MqttOutbox outbox, ILogger logger, string? password = null)
    {
        (_options, _outbox, _logger, _password) = (options, outbox, logger, password);
    }

    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>一条消息多久没有得到确认就断开重连。</summary>
    public TimeSpan PublishTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public bool IsConnected => _client.IsConnected;

    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>还没有得到云平台确认的消息数。</summary>
    public long Pending => Interlocked.Read(ref _pending) + _incoming.Count;

    private string Topic(string name) => $"ess/{_options.StationId}/{name}";

    public void Start() => _loop ??= Task.Run(RunAsync);

    /// <summary>运行数据按上报间隔抽取，不是每秒都发。</summary>
    public void Post(EssSample s)
    {
        if (s.Time - _lastTelemetry < TimeSpan.FromSeconds(_options.IntervalSeconds) && s.Time >= _lastTelemetry)
        {
            return;
        }

        _lastTelemetry = s.Time;
        Enqueue("telemetry", new
        {
            Ts = s.Time.ToUnixTimeMilliseconds(), s.State, Soc = Round(s.Soc), Voltage = Round(s.Voltage), Current = Round(s.Current),
            BatteryPower = Round(s.BatteryPowerKw), GridPower = Round(s.GridPowerKw), s.MaxCellMv, s.MinCellMv,
            s.MaxTemperature, s.MinTemperature, ChargedKwh = Round(s.ChargedKwh), DischargedKwh = Round(s.DischargedKwh),
            MeterPower = s.MeterKw is { } meter ? Round(meter) : (double?)null,
        }, important: false);
    }

    public void Post(AlarmEvent a) => Enqueue("alarm",
        new { Ts = a.Time.ToUnixTimeMilliseconds(), a.Code, Level = (int)a.Level, a.Message, a.Recovered }, important: true);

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

        try
        {
            await StoreIncomingAsync(); // 没来得及发的留在本地，下次启动继续
            if (_client.IsConnected)
            {
                await PublishStatusAsync("offline", CancellationToken.None);
                await _client.DisconnectAsync();
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogWarning("MQTT 关闭时出错：{Message}", ex.Message);
        }

        _client.Dispose();
        _cts.Dispose();
    }

    private static double Round(double value) => Math.Round(value, 1);

    private void Enqueue(string topic, object payload, bool important)
    {
        _incoming.Enqueue(new OutboxMessage(Topic(topic), JsonSerializer.Serialize(payload, JsonOptions), important));
        while (_incoming.Count > MaxInMemory)
        {
            _incoming.TryDequeue(out _); // 只有本地数据库长时间写不进去才会到这里
        }
    }

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        var nextConnect = 0L;
        var initialized = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!initialized)
                {
                    await _outbox.InitializeAsync();
                    initialized = true;
                }

                await StoreIncomingAsync();
                if (!_client.IsConnected && Environment.TickCount64 >= nextConnect)
                {
                    nextConnect = Environment.TickCount64 + (long)RetryInterval.TotalMilliseconds;
                    await ConnectAsync(ct);
                }

                if (_client.IsConnected)
                {
                    await SendPendingAsync(ct);
                }
            }
            catch (Exception ex) when (IsExpected(ex) || ct.IsCancellationRequested)
            {
                if (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning("MQTT 上报暂停：{Message}，本地已缓存 {Count} 条", ex.Message, Pending);
                }
            }

            try
            {
                await Task.Delay(200, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is MqttCommunicationException or MqttProtocolViolationException or SqliteException or IOException
            or TimeoutException or OperationCanceledException or InvalidOperationException;

    private async Task StoreIncomingAsync()
    {
        var messages = _incoming.ToArray();
        if (messages.Length > 0)
        {
            await _outbox.AddAsync(messages);
            for (var i = 0; i < messages.Length; i++)
            {
                _incoming.TryDequeue(out _); // 写库成功后才移除
            }
        }

        Interlocked.Exchange(ref _pending, await _outbox.CountAsync());
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(_options.Host, _options.Port)
            .WithClientId($"essmonitor-{_options.StationId}")
            .WithTimeout(TimeSpan.FromSeconds(5))
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            // 遗嘱：程序崩溃或断网时由服务器代发 offline，云端能及时知道站点离线。
            .WithWillTopic(Topic("status"))
            .WithWillPayload("offline")
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTlsOptions(o => o.UseTls(_options.UseTls));
        if (_options.UserName.Length > 0)
        {
            builder.WithCredentials(_options.UserName, _password);
        }

        var result = await _client.ConnectAsync(builder.Build(), ct);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
        {
            throw new IOException($"服务器拒绝连接：{result.ResultCode}");
        }

        await PublishStatusAsync("online", ct);
        _logger.LogInformation("MQTT 已连接 {Host}:{Port}，待补传 {Count} 条", _options.Host, _options.Port, Pending);
    }

    private Task<MqttClientPublishResult> PublishStatusAsync(string status, CancellationToken ct) =>
        PublishAsync(Topic("status"), status, retain: true, ct);

    /// <summary>
    /// 发布并等待确认。MQTTnet 在传了 ct 时不会自己超时：确认丢了而连接还在，就会一直等下去，后面的消息全部卡住。
    /// 所以这里限时，超时后断开，由主循环重连并从这一条接着补传。
    /// </summary>
    private async Task<MqttClientPublishResult> PublishAsync(string topic, string payload, bool retain, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PublishTimeout);
        try
        {
            return await _client.PublishStringAsync(topic, payload, MqttQualityOfServiceLevel.AtLeastOnce, retain, timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or MqttCommunicationException && !ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            // 取消时 MQTTnet 抛的可能是它自己的超时异常，也可能是 OperationCanceledException。
            using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _client.DisconnectAsync(new MqttClientDisconnectOptions(), closing.Token);
            throw new TimeoutException($"服务器 {PublishTimeout.TotalSeconds:0.#} 秒没有确认消息，已断开重连");
        }
    }

    private async Task SendPendingAsync(CancellationToken ct)
    {
        while (await _outbox.PeekAsync(BatchSize) is { Count: > 0 } batch)
        {
            long acknowledged = 0;
            try
            {
                foreach (var (id, topic, payload) in batch)
                {
                    var result = await PublishAsync(topic, payload, retain: false, ct);
                    if (!result.IsSuccess)
                    {
                        throw new IOException($"服务器拒收：{result.ReasonCode}");
                    }

                    acknowledged = id;
                    Interlocked.Increment(ref _sent);
                }
            }
            finally
            {
                if (acknowledged > 0)
                {
                    await _outbox.RemoveThroughAsync(acknowledged); // 中途断线时，已确认的部分不再重发
                }
            }

            await StoreIncomingAsync();
        }
    }
}
