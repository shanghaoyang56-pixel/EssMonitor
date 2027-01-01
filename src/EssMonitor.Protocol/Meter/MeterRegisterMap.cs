using EssMonitor.Core.Models;
using EssMonitor.Protocol.Modbus;

namespace EssMonitor.Protocol.Meter;

/// <summary>并网点电表的寄存器表，只读。内置的见 meter.json；换电表时提供外部 JSON 文件。</summary>
public sealed record MeterRegisterMap : RegisterMap
{
    public const byte UnitId = 1;

    private static readonly string[] Names = ["Power", "ImportedEnergy", "ExportedEnergy"];

    public static MeterRegisterMap BuiltIn { get; } = LoadEmbedded<MeterRegisterMap>("meter.json");

    public IReadOnlyList<RegisterBlock> Blocks => BlocksFor(Names);

    public static MeterRegisterMap Load(string path) => Load<MeterRegisterMap>(path);

    public static MeterRegisterMap Parse(string json) => Parse<MeterRegisterMap>(json);

    public override string? Validate() => ValidatePoints(["Power"], Names, ["Power"]);

    public MeterSnapshot Decode(IReadOnlyDictionary<int, ushort> registers, DateTimeOffset time)
    {
        var power = Points["Power"].Decode(registers);
        return new MeterSnapshot
        {
            Time = time,
            PowerKw = double.IsFinite(power) ? power : throw new InvalidDataException("Power 不是有效数字"),
            ImportedKwh = Value("ImportedEnergy", registers, double.NaN),
            ExportedKwh = Value("ExportedEnergy", registers, double.NaN),
        };
    }

    /// <summary>模拟器用：把快照编码成 (地址, 寄存器值)。</summary>
    public IEnumerable<(ushort Address, ushort[] Values)> Encode(MeterSnapshot s)
    {
        (string Name, double Value)[] values = [("Power", s.PowerKw), ("ImportedEnergy", s.ImportedKwh), ("ExportedEnergy", s.ExportedKwh)];
        return values.Where(v => Points.ContainsKey(v.Name)).Select(v => (Points[v.Name].Address, Points[v.Name].Encode(v.Value)));
    }
}
