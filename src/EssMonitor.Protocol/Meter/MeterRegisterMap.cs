using EssMonitor.Core.Models;

namespace EssMonitor.Protocol.Meter;

/// <summary>
/// 并网点电表的 Modbus TCP 保持寄存器表，地址从 0 开始，只读，32 位数高字在前。完整表格见 docs/protocol.md。
/// </summary>
public static class MeterRegisterMap
{
    public const byte UnitId = 1;
    public const ushort Start = 0;
    public const ushort Length = 6;

    public static ushort[] Encode(MeterSnapshot s)
    {
        var power = unchecked((uint)(int)Math.Clamp(Math.Round(s.PowerKw * 10), int.MinValue, int.MaxValue));
        var imported = (uint)Math.Round(s.ImportedKwh * 10);
        var exported = (uint)Math.Round(s.ExportedKwh * 10);
        return [(ushort)(power >> 16), (ushort)power, (ushort)(imported >> 16), (ushort)imported, (ushort)(exported >> 16), (ushort)exported];
    }

    public static MeterSnapshot Decode(ReadOnlySpan<ushort> r, DateTimeOffset time)
    {
        if (r.Length < Length)
        {
            throw new InvalidDataException($"电表数据应为 {Length} 个寄存器，实际 {r.Length} 个");
        }

        return new MeterSnapshot
        {
            Time = time,
            PowerKw = unchecked((int)((uint)r[0] << 16 | r[1])) / 10.0,
            ImportedKwh = ((uint)r[2] << 16 | r[3]) / 10.0,
            ExportedKwh = ((uint)r[4] << 16 | r[5]) / 10.0,
        };
    }
}
