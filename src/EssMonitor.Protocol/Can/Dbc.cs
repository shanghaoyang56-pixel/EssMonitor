using System.Globalization;
using System.Text.RegularExpressions;

namespace EssMonitor.Protocol.Can;

/// <summary>DBC 里的一个信号：起始位、长度、字节序、符号、换算系数和范围。</summary>
public sealed record DbcSignal(
    string Name, int StartBit, int Length, bool IsLittleEndian, bool IsSigned,
    double Factor, double Offset, double Minimum, double Maximum, string Unit)
{
    /// <summary>从报文数据里取出信号并换算成物理值：物理值 = 原始值 × Factor + Offset。</summary>
    public double Decode(ReadOnlySpan<byte> data)
    {
        ulong raw = 0;
        for (var i = 0; i < Length; i++)
        {
            var bit = BitPosition(i);
            if ((data[bit / 8] >> (bit % 8) & 1) != 0)
            {
                raw |= 1UL << i;
            }
        }

        if (IsSigned && Length < 64 && (raw >> (Length - 1) & 1) != 0)
        {
            raw |= ulong.MaxValue << Length; // 符号扩展
        }

        return (IsSigned ? (long)raw : raw) * Factor + Offset;
    }

    /// <summary>把物理值写进报文数据；超出 DBC 声明的范围会被截断，避免溢出成错误的值。</summary>
    public void Encode(Span<byte> data, double value)
    {
        if (Maximum > Minimum)
        {
            value = Math.Clamp(value, Minimum, Maximum);
        }

        var raw = (ulong)(long)Math.Round((value - Offset) / Factor);
        for (var i = 0; i < Length; i++)
        {
            var bit = BitPosition(i);
            var mask = (byte)(1 << (bit % 8));
            if ((raw >> i & 1) != 0)
            {
                data[bit / 8] |= mask;
            }
            else
            {
                data[bit / 8] &= (byte)~mask;
            }
        }
    }

    /// <summary>
    /// 信号第 i 位（0 为最低位）在报文里的位置。
    /// Intel（小端）：StartBit 是最低位，向上递增。
    /// Motorola（大端）：StartBit 是最高位，字节内向下走，到位 0 后跳到下一字节的位 7。
    /// </summary>
    private int BitPosition(int i)
    {
        if (IsLittleEndian)
        {
            return StartBit + i;
        }

        var fromMsb = Length - 1 - i;
        var linear = StartBit / 8 * 8 + (7 - StartBit % 8) + fromMsb;
        return linear / 8 * 8 + (7 - linear % 8);
    }

    internal bool Fits(int byteCount) =>
        Length is > 0 and <= 64 && StartBit >= 0 &&
        Enumerable.Range(0, Length).All(i => BitPosition(i) is var p && p >= 0 && p < byteCount * 8);
}

public sealed record DbcMessage(uint Id, bool IsExtended, string Name, int Length, IReadOnlyDictionary<string, DbcSignal> Signals)
{
    public IReadOnlyDictionary<string, double> Decode(CanFrame frame)
    {
        if (frame.Data.Length < Length)
        {
            throw new InvalidDataException($"{Name} 应为 {Length} 字节，实际 {frame.Data.Length} 字节");
        }

        return Signals.Values.ToDictionary(s => s.Name, s => s.Decode(frame.Data));
    }

    public CanFrame Encode(params (string Signal, double Value)[] values)
    {
        var data = new byte[Length];
        foreach (var (signal, value) in values)
        {
            Signals[signal].Encode(data, value);
        }

        return new CanFrame(Id, IsExtended, data);
    }
}

/// <summary>
/// 精简的 DBC 解析器：支持 BO_（报文）和 SG_（信号），覆盖 Intel / Motorola 字节序和有符号数。
/// 不支持多路复用信号（M / mX），遇到会直接报错而不是悄悄解错。
/// </summary>
public sealed partial class DbcDatabase
{
    private readonly Dictionary<uint, DbcMessage> _byId;
    private readonly Dictionary<string, DbcMessage> _byName;

    private DbcDatabase(IEnumerable<DbcMessage> messages)
    {
        _byName = messages.ToDictionary(m => m.Name);
        _byId = _byName.Values.ToDictionary(m => m.Id);
    }

    public DbcMessage this[string name] => _byName[name];

    public IReadOnlyCollection<DbcMessage> Messages => _byName.Values;

    public DbcMessage? Find(CanFrame frame) =>
        _byId.TryGetValue(frame.Id, out var m) && m.IsExtended == frame.IsExtended ? m : null;

    public static DbcDatabase Parse(string text)
    {
        var messages = new List<DbcMessage>();
        Dictionary<string, DbcSignal>? signals = null;
        var messageLength = 0;
        var lineNumber = 0;

        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            var line = rawLine.Trim();

            if (line.StartsWith("BO_ ", StringComparison.Ordinal))
            {
                var m = MessageRegex().Match(line);
                if (!m.Success)
                {
                    throw new FormatException($"DBC 第 {lineNumber} 行报文格式错误：{line}");
                }

                // DBC 约定：ID 最高位为 1 表示 29 位扩展帧。
                var rawId = uint.Parse(m.Groups["id"].Value, CultureInfo.InvariantCulture);
                messageLength = int.Parse(m.Groups["len"].Value, CultureInfo.InvariantCulture);
                signals = [];
                messages.Add(new DbcMessage(
                    rawId & CanFrame.MaxExtendedId, (rawId & 0x8000_0000) != 0, m.Groups["name"].Value, messageLength, signals));
            }
            else if (line.StartsWith("SG_ ", StringComparison.Ordinal))
            {
                var s = SignalRegex().Match(line);
                if (!s.Success || signals is null)
                {
                    throw new FormatException($"DBC 第 {lineNumber} 行信号格式错误或不支持：{line}");
                }

                int Int(string g) => int.Parse(s.Groups[g].Value, CultureInfo.InvariantCulture);
                double Num(string g) => double.Parse(s.Groups[g].Value, CultureInfo.InvariantCulture);

                var signal = new DbcSignal(
                    s.Groups["name"].Value, Int("start"), Int("len"),
                    s.Groups["order"].Value == "1", s.Groups["sign"].Value == "-",
                    Num("factor"), Num("offset"), Num("min"), Num("max"), s.Groups["unit"].Value);

                if (!signal.Fits(messageLength) || signal.Factor == 0)
                {
                    throw new FormatException($"DBC 第 {lineNumber} 行信号超出报文长度或系数为 0：{line}");
                }

                signals.Add(signal.Name, signal);
            }
        }

        return new DbcDatabase(messages);
    }

    [GeneratedRegex(@"^BO_\s+(?<id>\d+)\s+(?<name>\w+)\s*:\s*(?<len>[0-8])\s+\w+")]
    private static partial Regex MessageRegex();

    [GeneratedRegex(@"^SG_\s+(?<name>\w+)\s*:\s*(?<start>\d+)\|(?<len>\d+)@(?<order>[01])(?<sign>[+-])\s*\(\s*(?<factor>[-+\d.eE]+)\s*,\s*(?<offset>[-+\d.eE]+)\s*\)\s*\[\s*(?<min>[-+\d.eE]+)\s*\|\s*(?<max>[-+\d.eE]+)\s*\]\s*""(?<unit>[^""]*)""")]
    private static partial Regex SignalRegex();
}
