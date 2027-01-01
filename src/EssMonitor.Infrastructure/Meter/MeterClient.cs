using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Modbus;
using EssMonitor.Protocol.Meter;
using Microsoft.Extensions.Logging;
using NModbus;

namespace EssMonitor.Infrastructure.Meter;

/// <summary>并网点电表客户端，只读。</summary>
public sealed class MeterClient(string host, int port, byte unitId, ILogger logger, TimeProvider? time = null, MeterRegisterMap? map = null)
    : ModbusDevice("电表", host, port, unitId, logger, time)
{
    private readonly MeterRegisterMap _map = map ?? MeterRegisterMap.BuiltIn;
    private volatile MeterSnapshot _snapshot = new();

    public MeterSnapshot GetSnapshot() => _snapshot;

    protected override async Task ReadAsync(IModbusMaster master) =>
        _snapshot = _map.Decode(await ReadBlocksAsync(master, _map.ReadFunction, _map.Blocks), Time.GetUtcNow());
}
