using System.Buffers.Binary;
using EssMonitor.Core;
using EssMonitor.Protocol.Can;

namespace EssMonitor.Protocol.Bms;

/// <summary>上位机发给 BMS 的命令（EMS_Control 报文）。</summary>
public enum BmsCommand : byte
{
    CloseContactor = 1,
    OpenContactor = 2,
    ClearFault = 3,
}

public enum BmsAckResult : byte
{
    Accepted = 0,
    Rejected = 1,
}

/// <summary>
/// BMS CAN 协议：汇总类报文由 bms.dbc 描述；240 节电芯电压和 60 个温度点按 ID 递增分帧，用代码直接解。
/// 全部为 29 位扩展帧，完整说明见 docs/protocol.md。
/// </summary>
public static class BmsProtocol
{
    /// <summary>电芯电压帧：ID = 基址 + 帧序号，每帧 4 节，uint16 小端，单位 mV。</summary>
    public const uint CellVoltageBaseId = 0x1810_0000;
    public const int CellsPerFrame = 4;
    public const int CellFrameCount = PackLayout.CellCount / CellsPerFrame;

    /// <summary>温度帧：ID = 基址 + 帧序号，每帧最多 8 点，uint8，偏移 -40 °C，0xFF 表示无效。</summary>
    public const uint TemperatureBaseId = 0x1820_0000;
    public const int TemperaturesPerFrame = 8;
    public const int TemperatureFrameCount = (PackLayout.TemperatureCount + TemperaturesPerFrame - 1) / TemperaturesPerFrame;

    /// <summary>内置的 DBC。</summary>
    public static DbcDatabase Dbc { get; } = LoadDbc();

    /// <summary>程序用到的报文和信号。外部 DBC 可以改 ID、字节位置、字节序和系数，但这些名字必须有。</summary>
    private static readonly (string Message, string[] Signals)[] Required =
    [
        ("BMS_Status", ["PackVoltage", "PackCurrent", "Soc", "Soh", "State", "ContactorClosed", "LifeCounter"]),
        ("BMS_Limits", ["MaxChargeCurrent", "MaxDischargeCurrent"]),
        ("BMS_Extremes", ["MaxCellVoltage", "MinCellVoltage", "MaxCellIndex", "MinCellIndex", "MaxTemperature", "MinTemperature"]),
        ("BMS_Alarm", ["Faults", "Insulation"]),
        ("BMS_CommandAck", ["Command", "Sequence", "Result"]),
        ("EMS_Control", ["Command", "Sequence"]),
    ];

    /// <summary>读取外部 DBC 并检查用到的报文、信号是否齐全，有问题抛 FormatException 说明缺什么。</summary>
    public static DbcDatabase LoadExternal(string path)
    {
        DbcDatabase dbc;
        try
        {
            dbc = DbcDatabase.Parse(File.ReadAllText(path));
        }
        catch (ArgumentException ex)
        {
            throw new FormatException($"DBC 里有重复的报文或信号：{ex.Message}", ex);
        }

        var names = dbc.Messages.ToDictionary(m => m.Name);
        var missing = Required.SelectMany(r => names.TryGetValue(r.Message, out var message)
            ? r.Signals.Where(s => !message.Signals.ContainsKey(s)).Select(s => $"{r.Message}.{s}")
            : [r.Message]).ToList();
        return missing.Count == 0 ? dbc : throw new FormatException($"DBC 缺少：{string.Join("、", missing)}");
    }

    public static CanFrame EncodeCells(int frameIndex, ReadOnlySpan<ushort> cellsMv)
    {
        var data = new byte[CellsPerFrame * 2];
        for (var i = 0; i < CellsPerFrame; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), cellsMv[frameIndex * CellsPerFrame + i]);
        }

        return new CanFrame(CellVoltageBaseId + (uint)frameIndex, true, data);
    }

    /// <summary>是电芯电压帧就写进 cellsMv 并返回 true。</summary>
    public static bool TryDecodeCells(CanFrame frame, Span<ushort> cellsMv)
    {
        var index = frame.Id - CellVoltageBaseId;
        if (!frame.IsExtended || index >= CellFrameCount || frame.Data.Length != CellsPerFrame * 2)
        {
            return false;
        }

        for (var i = 0; i < CellsPerFrame; i++)
        {
            cellsMv[(int)index * CellsPerFrame + i] = BinaryPrimitives.ReadUInt16LittleEndian(frame.Data.AsSpan(i * 2));
        }

        return true;
    }

    public static CanFrame EncodeTemperatures(int frameIndex, ReadOnlySpan<double> temperatures)
    {
        var start = frameIndex * TemperaturesPerFrame;
        var count = Math.Min(TemperaturesPerFrame, temperatures.Length - start);
        var data = new byte[count];
        for (var i = 0; i < count; i++)
        {
            data[i] = (byte)Math.Clamp(Math.Round(temperatures[start + i]) + 40, 0, 254);
        }

        return new CanFrame(TemperatureBaseId + (uint)frameIndex, true, data);
    }

    public static bool TryDecodeTemperatures(CanFrame frame, Span<double> temperatures)
    {
        var index = frame.Id - TemperatureBaseId;
        if (!frame.IsExtended || index >= TemperatureFrameCount)
        {
            return false;
        }

        var start = (int)index * TemperaturesPerFrame;
        for (var i = 0; i < frame.Data.Length && start + i < temperatures.Length; i++)
        {
            temperatures[start + i] = frame.Data[i] == 0xFF ? double.NaN : frame.Data[i] - 40;
        }

        return true;
    }

    private static DbcDatabase LoadDbc()
    {
        using var stream = typeof(BmsProtocol).Assembly.GetManifestResourceStream("bms.dbc")
                           ?? throw new InvalidOperationException("找不到内嵌的 bms.dbc");
        using var reader = new StreamReader(stream);
        return DbcDatabase.Parse(reader.ReadToEnd());
    }
}
