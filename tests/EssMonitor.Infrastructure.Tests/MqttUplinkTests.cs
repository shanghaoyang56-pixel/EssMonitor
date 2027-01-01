using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Cloud;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Server;

namespace EssMonitor.Infrastructure.Tests;

/// <summary>对接进程内真实的 MQTT 服务器，验证上报、断网缓存和补传。</summary>
public sealed class MqttUplinkTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("mqtt-test-").FullName;
    private readonly ConcurrentQueue<(string Topic, string Payload)> _received = new();
    private readonly int _port = FreePort();
    private readonly ConcurrentQueue<string> _log = new();
    private MqttServer? _server;
    private Func<InterceptingPublishEventArgs, Task>? _onPublish;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await StopServerAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private MqttUplink CreateUplink(int capacity = 200_000)
    {
        var uplink = new MqttUplink(new MqttOptions { Enabled = true, Port = _port, StationId = "s1", IntervalSeconds = 5 },
            new MqttOutbox(Path.Combine(_dir, "outbox.db")) { Capacity = capacity }, new ListLogger(_log))
        {
            RetryInterval = TimeSpan.FromMilliseconds(200),
            PublishTimeout = TimeSpan.FromSeconds(3),
        };
        uplink.Start();
        return uplink;
    }

    private async Task StartServerAsync()
    {
        var factory = new MqttFactory();
        _server = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None).WithDefaultEndpointPort(_port).Build());
        _server.InterceptingPublishAsync += async e =>
        {
            _received.Enqueue((e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString()));
            await (_onPublish?.Invoke(e) ?? Task.CompletedTask);
        };
        await _server.StartAsync();
    }

    private async Task StopServerAsync()
    {
        if (_server is { } server)
        {
            _server = null;
            await server.StopAsync();
            server.Dispose();
        }
    }

    private static EssSample Sample(int seconds) =>
        new(T0.AddSeconds(seconds), 790.52, -45.6, 55.5, -36, -36.6, 3312, 3301, 28, 25, "Running", 123.4, 98.7);

    /// <summary>收到的遥测时间戳，按首次收到的顺序。QoS 1 允许重复投递，所以和云端一样先去重。</summary>
    private List<long> TelemetryTimes() => _received.Where(m => m.Topic == "ess/s1/telemetry")
        .Select(m => JsonDocument.Parse(m.Payload).RootElement.GetProperty("ts").GetInt64()).Distinct().ToList();

    private async Task WaitAsync(Func<bool> condition, string what)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 300, $"等待超时：{what}。收到 {_received.Count} 条，遥测去重后 {TelemetryTimes().Count} 条；日志：{string.Join(" | ", _log.TakeLast(8))}");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task PublishesTelemetryAtIntervalAndAlarmsImmediately()
    {
        await StartServerAsync();
        await using var uplink = CreateUplink();
        for (var i = 0; i <= 10; i++)
        {
            uplink.Post(Sample(i)); // 每秒一条，按 5 秒间隔应只发 0、5、10
        }

        uplink.Post(new AlarmEvent(T0, "CELL_OV_2", AlarmLevel.Critical, "单体过压"));
        await WaitAsync(() => _received.Count >= 5 && uplink.Pending == 0, "全部上报");

        Assert.Equal(("ess/s1/status", "online"), _received.First());
        Assert.Equal([0, 5000, 10000], TelemetryTimes().Select(t => t - T0.ToUnixTimeMilliseconds()));
        var alarm = _received.First(m => m.Topic == "ess/s1/alarm").Payload;
        Assert.Contains("\"code\":\"CELL_OV_2\"", alarm);
        Assert.Contains("单体过压", alarm);
    }

    [Fact]
    public async Task CachesWhileOfflineAcrossRestartAndResendsInOrder()
    {
        await using (var uplink = CreateUplink())
        {
            for (var i = 0; i < 300; i++)
            {
                uplink.Post(Sample(i * 5));
            }

            await Task.Delay(500);
            Assert.False(uplink.IsConnected);
            Assert.Equal(300, uplink.Pending);
        }

        await StartServerAsync(); // 程序重启后网络恢复
        await using var restarted = CreateUplink();
        await WaitAsync(() => TelemetryTimes().Count == 300 && restarted.Pending == 0, "补传");
        var times = TelemetryTimes();
        Assert.Equal(times.Order(), times);
    }

    /// <summary>连接还在，但服务器漏掉一条消息的确认：不能一直等下去，要重连后接着补传。</summary>
    [Fact]
    public async Task ResendsWhenAnAcknowledgementNeverArrives()
    {
        var swallowed = 0;
        _onPublish = e => e.ApplicationMessage.Topic.EndsWith("telemetry") && Interlocked.Increment(ref swallowed) == 3
            ? Task.Delay(Timeout.Infinite, e.CancellationToken)
            : Task.CompletedTask;
        await StartServerAsync();
        await using var uplink = CreateUplink();
        for (var i = 0; i < 6; i++)
        {
            uplink.Post(Sample(i * 5));
        }

        await WaitAsync(() => TelemetryTimes().Count == 6 && uplink.Pending == 0, "补传");
        Assert.Equal(TelemetryTimes().Order(), TelemetryTimes());
        Assert.Equal(7, _received.Count(m => m.Topic == "ess/s1/telemetry")); // 没确认的那条重发了一次
    }

    [Fact]
    public async Task RecoversWhenServerRestarts()
    {
        await StartServerAsync();
        await using var uplink = CreateUplink();
        uplink.Post(Sample(0));
        await WaitAsync(() => TelemetryTimes().Count == 1, "首次上报");

        await StopServerAsync();
        uplink.Post(Sample(5));
        uplink.Post(Sample(10));
        await WaitAsync(() => uplink is { IsConnected: false, Pending: 2 }, "断线缓存");

        await StartServerAsync();
        await WaitAsync(() => TelemetryTimes().Count == 3 && uplink.Pending == 0, "恢复补传");
    }

    [Fact]
    public async Task DropsOldestTelemetryButKeepsAlarmsWhenFull()
    {
        var outbox = new MqttOutbox(Path.Combine(_dir, "full.db")) { Capacity = 10 };
        await outbox.InitializeAsync();
        await outbox.AddAsync([new OutboxMessage("alarm", "a", true)]);
        await outbox.AddAsync(Enumerable.Range(0, 30).Select(i => new OutboxMessage("telemetry", i.ToString(), false)).ToList());

        var remaining = await outbox.PeekAsync(100);
        Assert.Equal(10, remaining.Count);
        Assert.Equal("a", remaining[0].Payload);
        Assert.Equal("29", remaining[^1].Payload);
    }

    private sealed class ListLogger(ConcurrentQueue<string> log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            log.Enqueue(formatter(state, exception));
    }
}
