using EssMonitor.Core.Models;
using EssMonitor.Protocol.Meter;
using EssMonitor.Protocol.Modbus;
using EssMonitor.Protocol.Pcs;

namespace EssMonitor.Protocol.Tests;

public class RegisterMapTests
{
    private static string MapPath(string name) => Path.Combine(AppContext.BaseDirectory, "maps", name);

    internal static Dictionary<int, ushort> Flatten(IEnumerable<(ushort Address, ushort[] Values)> points) =>
        points.SelectMany(p => p.Values.Select((v, i) => (Key: p.Address + i, v))).ToDictionary(x => x.Key, x => x.v);

    private static double RoundTrip(RegisterPoint p, double value) => p.Decode(Flatten([(p.Address, p.Encode(value))]));

    /// <summary>内置寄存器表的地址不能变，否则和已部署的设备对不上。</summary>
    [Fact]
    public void BuiltInMapsKeepTheDocumentedLayout()
    {
        var pcs = PcsRegisterMap.BuiltIn;
        Assert.Equal([new RegisterBlock(0, 13)], pcs.MeasurementBlocks);
        Assert.Equal([new RegisterBlock(101, 4)], pcs.ControlBlocks);
        Assert.Equal([100, 101, 102, 103, 104], new[] { "RunCommand", "PowerSetpoint", "FaultReset", "Heartbeat", "WatchdogTimeout" }.Select(n => (int)pcs.Points[n].Address));
        Assert.Equal([unchecked((ushort)-900)], pcs.Points["PowerSetpoint"].Encode(-90));
        Assert.Equal([new RegisterBlock(0, 6)], MeterRegisterMap.BuiltIn.Blocks);
    }

    [Theory]
    [InlineData(RegisterType.Int16, 0.1, false, -87.6)]
    [InlineData(RegisterType.Int16, -0.1, false, 87.6)] // 系数为负：设备的功率方向和本项目相反
    [InlineData(RegisterType.Int32, 0.1, true, -5000)]
    [InlineData(RegisterType.UInt32, 0.1, true, 123456.7)]
    [InlineData(RegisterType.Float32, -0.001, true, 50)]
    public void PointsRoundTrip(RegisterType type, double scale, bool lowFirst, double value) =>
        Assert.Equal(value, RoundTrip(new RegisterPoint { Address = 7, Type = type, Scale = scale, LowWordFirst = lowFirst }, value), 3);

    [Fact]
    public void WordOrderMatchesTheRawBytes()
    {
        var p = new RegisterPoint { Address = 0, Type = RegisterType.Float32 };
        Assert.Equal([0x42C8, 0], p.Encode(100)); // 100.0f = 0x42C80000
        Assert.Equal([0, 0x42C8], (p with { LowWordFirst = true }).Encode(100));
    }

    [Theory]
    [InlineData(99.9, 1, 99)]    // 设定分辨率 1 kW：下发值不能比限值大
    [InlineData(-99.9, 1, -99)]
    [InlineData(40.2, 0.1, 40.2)] // 除法误差不能让它变成 40.1
    public void SetpointNeverExceedsTheLimit(double kw, double scale, double expected)
    {
        var p = new RegisterPoint { Address = 0, Type = RegisterType.Int16, Scale = scale };
        Assert.Equal(expected, p.Decode(Flatten([(0, p.Encode(kw, towardZero: true))])), 6);
    }

    [Fact]
    public void GapsAreOnlyReadWhenAllowed()
    {
        const string json = """{ "maxGap": GAP, "points": { "Power": { "address": 0, "type": "Int16" }, "ImportedEnergy": { "address": 3 }, "ExportedEnergy": { "address": 4 } } }""";
        Assert.Equal([new RegisterBlock(0, 1), new RegisterBlock(3, 2)], MeterRegisterMap.Parse(json.Replace("GAP", "1")).Blocks);
        Assert.Equal([new RegisterBlock(0, 5)], MeterRegisterMap.Parse(json.Replace("GAP", "2")).Blocks);
    }

    [Fact]
    public void ExampleMapsAreValidAndRoundTrip()
    {
        var map = PcsRegisterMap.Load(MapPath("pcs-example.json"));
        var s = new PcsSnapshot { RunState = PcsRunState.Running, ActivePowerKw = -87.5, GridVoltage = 400, GridFrequency = 50, FaultCode = PcsRegisterMap.WatchdogFaultCode };
        var setpoint = map.Points["PowerSetpoint"];
        var decoded = map.Decode(Flatten(map.EncodeMeasurements(s)), Flatten([(setpoint.Address, setpoint.Encode(-90))]), default);

        Assert.Equal((PcsRunState.Running, -87.5, -90, true), (decoded.RunState, decoded.ActivePowerKw, decoded.PowerSetpointKw, decoded.WatchdogTripped));
        Assert.True(double.IsNaN(decoded.DcVoltage)); // 表里没有的测量点是 NaN，不能当成 0
        Assert.Equal(12.5, MeterRegisterMap.Load(MapPath("meter-example.json")) is var m ? m.Decode(Flatten(m.Encode(new MeterSnapshot { PowerKw = 12.5 })), default).PowerKw : 0, 3);
    }

    [Fact]
    public void InvalidFloatEnergyIsTreatedAsMissing()
    {
        var map = PcsRegisterMap.BuiltIn with
        {
            Points = new Dictionary<string, RegisterPoint>(PcsRegisterMap.BuiltIn.Points) { ["ChargedEnergy"] = new() { Address = 8, Type = RegisterType.Float32 } },
        };
        var registers = Enumerable.Range(0, 105).ToDictionary(i => i, _ => (ushort)0);
        registers[8] = 0x7FC0; // 浮点 NaN
        Assert.Equal(0, map.Decode(registers, registers, default).ChargedKwh);
    }

    [Fact]
    public void UnknownRunStateIsRejected()
    {
        var registers = Enumerable.Range(0, 105).ToDictionary(i => i, _ => (ushort)9);
        Assert.Throws<InvalidDataException>(() => PcsRegisterMap.BuiltIn.Decode(registers, registers, default));
    }

    /// <summary>每一种写错的寄存器表都要在加载时拦住，而不是连上设备之后才出问题。</summary>
    [Theory]
    [InlineData("\"Stopped\", ", "\"Stoped\", ", "格式不对")]
    [InlineData("\"scale\": 0.5", "\"scal\": 0.5", "格式不对")]
    [InlineData("\"scale\": 0.5", "\"scale\": 0", "scale 不能为 0")]
    [InlineData("\"type\": \"Int16\", \"scale\": 0.5", "\"scale\": 0.5", "有正负方向")]
    [InlineData("\"RunCommand\"", "\"RunComand\"", "缺少：RunCommand")]
    [InlineData("\"Heartbeat\"", "\"HeartBeat\"", "不认识的数据点：HeartBeat")]
    [InlineData("\"address\": 21", "\"address\": 20", "地址重叠")]
    [InlineData("\"2\": \"Fault\"", "\"2\": \"Running\"", "没有对应 Fault")]
    [InlineData("\"stopValue\": 0", "\"stopValue\": 1", "不能相同")]
    [InlineData("\"stopValue\": 0", "\"stopValue\": -1", "超出 RunCommand")]
    [InlineData("\"WatchdogTimeout\": { \"address\": 23", "\"WatchdogTimeout\": { \"scale\": 10, \"address\": 23", "至少要能表示 1 秒")]
    [InlineData("\"Heartbeat\": { \"address\": 22 },", "", "必须有 Heartbeat")]
    [InlineData("\"readFunction\": 3", "\"readFunction\": 2", "readFunction")]
    [InlineData("\"writeFunction\": 6", "\"writeFunction\": 5", "writeFunction")]
    public void MistakesAreReported(string original, string replacement, string expected)
    {
        const string valid = """
            { "readFunction": 3, "writeFunction": 6, "startValue": 1, "stopValue": 0,
              "runStates": { "0": "Stopped", "1": "Running", "2": "Fault" },
              "points": { "RunState": { "address": 0 }, "ActivePower": { "address": 1, "type": "Int16" },
                "RunCommand": { "address": 20 }, "PowerSetpoint": { "address": 21, "type": "Int16", "scale": 0.5 },
                "Heartbeat": { "address": 22 }, "WatchdogTimeout": { "address": 23 } } }
            """;
        PcsRegisterMap.Parse(valid);
        Assert.Contains(original, valid);
        Assert.Contains(expected, Assert.Throws<FormatException>(() => PcsRegisterMap.Parse(valid.Replace(original, replacement))).Message);
    }
}
