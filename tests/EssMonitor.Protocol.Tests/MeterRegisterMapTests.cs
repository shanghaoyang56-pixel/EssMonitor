using EssMonitor.Core.Models;
using EssMonitor.Protocol.Meter;

namespace EssMonitor.Protocol.Tests;

public class MeterRegisterMapTests
{
    [Theory]
    [InlineData(123.4)]
    [InlineData(-45.6)]     // 倒送
    [InlineData(-5000)]     // 超过 int16 能表示的 ±3276.7 kW
    [InlineData(0)]
    public void RoundTrips(double kw)
    {
        var time = DateTimeOffset.UnixEpoch;
        var meter = new MeterSnapshot { Time = time, PowerKw = kw, ImportedKwh = 123_456.7, ExportedKwh = 8.9 };
        Assert.Equal(meter, MeterRegisterMap.BuiltIn.Decode(RegisterMapTests.Flatten(MeterRegisterMap.BuiltIn.Encode(meter)), time));
    }

    [Fact]
    public void HighWordComesFirst()
    {
        Assert.Equal([0xFFFF, 0xFF9C, 0x0001, 0x86A0, 0, 0],
            MeterRegisterMap.BuiltIn.Encode(new MeterSnapshot { PowerKw = -10, ImportedKwh = 10_000 }).SelectMany(p => p.Values));
    }
}
