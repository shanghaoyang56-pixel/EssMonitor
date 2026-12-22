using System.Net;
using MQTTnet;
using MQTTnet.Server;

namespace EssMonitor.Simulator;

/// <summary>内置的 MQTT 服务器，代替云平台：打印收到的消息，不用另外安装服务器就能体验上报功能。只监听本机。</summary>
public sealed class MqttBroker(int port, Action<string> log) : IAsyncDisposable
{
    private MqttServer? _server;

    public async Task StartAsync()
    {
        var factory = new MqttFactory();
        var server = _server = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointBoundIPV6Address(IPAddress.None)
            .WithDefaultEndpointPort(port)
            .Build());
        server.InterceptingPublishAsync += e =>
        {
            log($"MQTT {e.ApplicationMessage.Topic}：{e.ApplicationMessage.ConvertPayloadToString()}");
            return Task.CompletedTask;
        };
        await server.StartAsync();
        log($"云平台：MQTT 服务器，127.0.0.1:{port}");
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync();
            _server.Dispose();
        }
    }
}
