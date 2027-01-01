using EssMonitor.Core;
using EssMonitor.Core.Models;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Can;
using EssMonitor.Protocol.Pcs;

namespace EssMonitor.Protocol.Tests;

public class DbcTests
{
    private static DbcSignal Signal(string definition) =>
        DbcDatabase.Parse($"BO_ 100 Msg: 8 ECU\n SG_ {definition}")["Msg"].Signals.Values.Single();

    [Fact]
    public void IntelSignalUsesLowByteFirst()
    {
        var s = Signal("V : 8|16@1+ (0.1,0) [0|6553.5] \"V\" X");
        Assert.Equal(0x1234 * 0.1, s.Decode([0, 0x34, 0x12, 0, 0, 0, 0, 0]), 6);
    }

    [Fact]
    public void MotorolaSignalUsesHighByteFirst()
    {
        // 大端信号的起始位是最高位：7|16 覆盖第 0、1 字节，高字节在前。
        var s = Signal("V : 7|16@0+ (1,0) [0|65535] \"\" X");
        Assert.Equal(0x1234, s.Decode([0x12, 0x34, 0, 0, 0, 0, 0, 0]));
    }

    [Fact]
    public void MotorolaSignalAcrossByteBoundary()
    {
        // 起始位 3，长 12：第 0 字节低 4 位 + 第 1 字节全部。
        var s = Signal("V : 3|12@0+ (1,0) [0|4095] \"\" X");
        Assert.Equal(0xABC, s.Decode([0xFA, 0xBC, 0, 0, 0, 0, 0, 0]));
    }

    [Theory]
    [InlineData("V : 5|11@1- (0.5,-10) [-500|500] \"\" X", -123.5)]
    [InlineData("V : 5|11@1- (0.5,-10) [-500|500] \"\" X", 77)]
    [InlineData("V : 13|11@0- (0.5,-10) [-500|500] \"\" X", -123.5)]
    public void EncodeDecodeRoundTripWithoutTouchingOtherBits(string definition, double value)
    {
        var s = Signal(definition);
        var data = Enumerable.Repeat((byte)0xFF, 8).ToArray();
        s.Encode(data, value);
        Assert.Equal(value, s.Decode(data), 6);

        // 其余位应保持为 1：把信号本身的位写满后应全部恢复成 0xFF。
        var full = new DbcSignal("F", s.StartBit, s.Length, s.IsLittleEndian, false, 1, 0, 0, 0, "");
        full.Encode(data, (1 << s.Length) - 1);
        Assert.All(data, b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public void EncodeClampsToDeclaredRange()
    {
        var s = Signal("V : 0|8@1+ (1,0) [0|100] \"\" X");
        var data = new byte[8];
        s.Encode(data, 300);
        Assert.Equal(100, data[0]);
    }

    [Theory]
    [InlineData("BO_ 100 Msg: 2 ECU\n SG_ V : 8|16@1+ (1,0) [0|1] \"\" X")]   // 超出报文长度
    [InlineData("BO_ 100 Msg: 8 ECU\n SG_ V m0 : 0|8@1+ (1,0) [0|1] \"\" X")] // 多路复用不支持
    [InlineData(" SG_ V : 0|8@1+ (1,0) [0|1] \"\" X")]                         // 信号不属于任何报文
    public void InvalidDefinitionsThrow(string text)
    {
        Assert.Throws<FormatException>(() => DbcDatabase.Parse(text));
    }

    [Fact]
    public void BmsStatusRoundTrip()
    {
        var message = BmsProtocol.Dbc["BMS_Status"];
        var frame = message.Encode(
            ("PackVoltage", 768.4), ("PackCurrent", -130.2), ("Soc", 55.5), ("State", (int)BmsState.Charging),
            ("ContactorClosed", 1), ("Soh", 98.5), ("LifeCounter", 200));

        Assert.True(frame.IsExtended);
        Assert.Equal(0x18010001u, frame.Id);
        var v = BmsProtocol.Dbc.Find(frame)!.Decode(frame);
        Assert.Equal(768.4, v["PackVoltage"], 6);
        Assert.Equal(-130.2, v["PackCurrent"], 6);
        Assert.Equal(55.5, v["Soc"], 6);
        Assert.Equal(1, v["State"]);
        Assert.Equal(1, v["ContactorClosed"]);
        Assert.Equal(98.5, v["Soh"], 6);
        Assert.Equal(200, v["LifeCounter"]);
    }

    [Fact]
    public void SignalsWithinAMessageDoNotOverlap()
    {
        foreach (var message in BmsProtocol.Dbc.Messages)
        {
            var used = new byte[message.Length];
            foreach (var s in message.Signals.Values)
            {
                var one = new byte[message.Length];
                new DbcSignal("F", s.StartBit, s.Length, s.IsLittleEndian, false, 1, 0, 0, 0, "").Encode(one, Math.Pow(2, s.Length) - 1);
                for (var i = 0; i < used.Length; i++)
                {
                    Assert.True((used[i] & one[i]) == 0, $"{message.Name}.{s.Name} 与其他信号重叠");
                    used[i] |= one[i];
                }
            }
        }
    }

    [Fact]
    public void AllCellsAndTemperaturesRoundTrip()
    {
        var cells = Enumerable.Range(0, PackLayout.CellCount).Select(i => (ushort)(3200 + i)).ToArray();
        var temps = Enumerable.Range(0, PackLayout.TemperatureCount).Select(i => i - 20.0).ToArray();
        var cellsOut = new ushort[cells.Length];
        var tempsOut = new double[temps.Length];

        for (var i = 0; i < BmsProtocol.CellFrameCount; i++)
        {
            Assert.True(BmsProtocol.TryDecodeCells(BmsProtocol.EncodeCells(i, cells), cellsOut));
        }

        for (var i = 0; i < BmsProtocol.TemperatureFrameCount; i++)
        {
            Assert.True(BmsProtocol.TryDecodeTemperatures(BmsProtocol.EncodeTemperatures(i, temps), tempsOut));
        }

        Assert.Equal(cells, cellsOut);
        Assert.Equal(temps, tempsOut);
        Assert.False(BmsProtocol.TryDecodeCells(new CanFrame(BmsProtocol.CellVoltageBaseId + 60, true, new byte[8]), cellsOut));
        Assert.False(BmsProtocol.TryDecodeCells(new CanFrame(1, true, new byte[8]), cellsOut));
    }

    [Fact]
    public void PcsRegistersRoundTrip()
    {
        var time = DateTimeOffset.UnixEpoch;
        var s = new PcsSnapshot
        {
            Time = time, RunState = PcsRunState.Running, ActivePowerKw = -87.6, ReactivePowerKvar = 1.2, GridVoltage = 398.5,
            GridFrequency = 49.98, DcVoltage = 770.1, DcCurrent = -113.7, IgbtTemperature = -5.5,
            ChargedKwh = 12345.6, DischargedKwh = 7000.1, FaultCode = 7, PowerSetpointKw = -90,
        };

        var map = PcsRegisterMap.BuiltIn;
        var setpoint = map.Points[PcsRegisterMap.PowerSetpoint];
        Assert.Equal(s, map.Decode(RegisterMapTests.Flatten(map.EncodeMeasurements(s)), RegisterMapTests.Flatten([(setpoint.Address, setpoint.Encode(-90))]), time));
    }
}
