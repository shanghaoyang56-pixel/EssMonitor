namespace EssMonitor.Protocol.Can;

/// <summary>一帧经典 CAN 数据帧（最多 8 字节）。</summary>
/// <param name="Id">标识符：标准帧 11 位，扩展帧 29 位。</param>
/// <param name="IsExtended">是否为 29 位扩展帧。</param>
/// <param name="Data">0–8 字节数据。</param>
public sealed record CanFrame(uint Id, bool IsExtended, byte[] Data)
{
    public const uint MaxStandardId = 0x7FF;
    public const uint MaxExtendedId = 0x1FFF_FFFF;

    public override string ToString() =>
        $"{(IsExtended ? Id.ToString("X8") : Id.ToString("X3"))} [{Data.Length}] {string.Join(' ', Data.Select(b => b.ToString("X2")))}";
}
