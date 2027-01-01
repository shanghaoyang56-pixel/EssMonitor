using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EssMonitor.Protocol.Modbus;

public enum RegisterType
{
    UInt16,
    Int16,
    UInt32,
    Int32,
    Float32,
}

/// <summary>一个数据点：工程值 = 寄存器原始值 × Scale。Scale 可以为负，用于功率方向和本项目约定相反的设备。</summary>
public sealed record RegisterPoint
{
    /// <summary>协议地址，从 0 开始。说明书写 40001 的，这里填 0。</summary>
    public required ushort Address { get; init; }

    public RegisterType Type { get; init; } = RegisterType.UInt16;
    public double Scale { get; init; } = 1;

    /// <summary>32 位数低字在前。默认高字在前。</summary>
    public bool LowWordFirst { get; init; }

    [JsonIgnore]
    public int Length => Type is RegisterType.UInt16 or RegisterType.Int16 ? 1 : 2;

    [JsonIgnore]
    public bool IsSigned => Type is RegisterType.Int16 or RegisterType.Int32 or RegisterType.Float32;

    public double Decode(IReadOnlyDictionary<int, ushort> registers) =>
        Math.Round(DecodeRaw(registers) * Scale, 9); // 去掉 876 × 0.1 = 87.60000000000001 这类尾数

    private double DecodeRaw(IReadOnlyDictionary<int, ushort> registers)
    {
        var first = registers[Address];
        if (Length == 1)
        {
            return Type == RegisterType.Int16 ? unchecked((short)first) : first;
        }

        var second = registers[Address + 1];
        var bits = LowWordFirst ? (uint)second << 16 | first : (uint)first << 16 | second;
        return Type switch
        {
            RegisterType.UInt32 => bits,
            RegisterType.Int32 => unchecked((int)bits),
            _ => BitConverter.UInt32BitsToSingle(bits),
        };
    }

    /// <param name="value">工程值，超出寄存器能表示的范围时取边界值。</param>
    /// <param name="towardZero">向 0 取整而不是四舍五入。功率设定用它，保证实际下发不会超过限值。</param>
    public ushort[] Encode(double value, bool towardZero = false)
    {
        var raw = value / Scale;
        if (Type == RegisterType.Float32)
        {
            return Split(BitConverter.SingleToUInt32Bits((float)raw));
        }

        // 1e-6 抵消除法误差，否则 40.2 / 0.1 可能得到 401.99999，被截成 401。
        raw = towardZero ? Math.Truncate(raw + Math.Sign(raw) * 1e-6) : Math.Round(raw);
        return Type switch
        {
            RegisterType.UInt16 => [(ushort)Math.Clamp(raw, 0, ushort.MaxValue)],
            RegisterType.Int16 => [unchecked((ushort)(short)Math.Clamp(raw, short.MinValue, short.MaxValue))],
            RegisterType.UInt32 => Split((uint)Math.Clamp(raw, 0, uint.MaxValue)),
            _ => Split(unchecked((uint)(int)Math.Clamp(raw, int.MinValue, int.MaxValue))),
        };
    }

    private ushort[] Split(uint bits)
    {
        var (high, low) = ((ushort)(bits >> 16), (ushort)bits);
        return LowWordFirst ? [low, high] : [high, low];
    }
}

/// <summary>一次读取的连续寄存器。</summary>
public readonly record struct RegisterBlock(ushort Start, ushort Count);

/// <summary>寄存器表的公共部分。用 JSON 文件描述，换设备时换文件，不改代码。</summary>
public abstract record RegisterMap
{
    private const int MaxBlockLength = 120; // Modbus 一次最多读 125 个

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, // 字段名拼错时报错，而不是悄悄用默认值
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    public string Name { get; init; } = "";

    /// <summary>读测量点用的功能码：3 为保持寄存器，4 为输入寄存器。</summary>
    public int ReadFunction { get; init; } = 3;

    /// <summary>两个点之间空着不超过这么多个寄存器时合并成一次读取。有的设备读到未定义地址会报错，所以默认 0。</summary>
    public int MaxGap { get; init; }

    public required IReadOnlyDictionary<string, RegisterPoint> Points { get; init; }

    /// <summary>检查寄存器表；没有问题返回 null。</summary>
    public abstract string? Validate();

    /// <summary>读取外部文件并检查，有问题抛 FormatException 说明原因。</summary>
    protected static T Load<T>(string path) where T : RegisterMap => Parse<T>(File.ReadAllText(path));

    protected static T LoadEmbedded<T>(string resource) where T : RegisterMap
    {
        using var stream = typeof(RegisterMap).Assembly.GetManifestResourceStream(resource)
                           ?? throw new InvalidOperationException($"找不到内嵌的 {resource}");
        using var reader = new StreamReader(stream);
        return Parse<T>(reader.ReadToEnd());
    }

    protected static T Parse<T>(string json) where T : RegisterMap
    {
        T map;
        try
        {
            map = JsonSerializer.Deserialize<T>(json, Options) ?? throw new FormatException("寄存器表是空的");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"寄存器表格式不对{(ex.LineNumber is { } line ? $"（第 {line + 1} 行）" : "")}：{ex.Message}", ex);
        }

        return map.Validate() is { } problem ? throw new FormatException(problem) : map;
    }

    protected string? ValidatePoints(string[] required, string[] optional, string[] signed) =>
        ReadFunction is not (3 or 4) ? "readFunction 应为 3 或 4"
        : MaxGap is < 0 or > 50 ? "maxGap 应在 0–50 之间"
        : Points is null ? "寄存器表缺少 points"
        : Points.Any(p => p.Value is null) ? "数据点不能为 null"
        : Join(required.Where(r => !Points.ContainsKey(r))) is { } missing ? $"寄存器表缺少：{missing}"
        : Join(Points.Keys.Except(required).Except(optional)) is { } unknown ? $"寄存器表里有不认识的数据点：{unknown}"
        : Join(Points.Where(p => !double.IsFinite(p.Value.Scale) || p.Value.Scale == 0).Select(p => p.Key)) is { } scale ? $"scale 不能为 0：{scale}"
        : Join(Points.Where(p => p.Value.Address + p.Value.Length > 65536).Select(p => p.Key)) is { } range ? $"地址超出范围：{range}"
        : Join(signed.Where(s => Points.TryGetValue(s, out var p) && !p.IsSigned)) is { } unsigned ? $"有正负方向，类型必须是 Int16、Int32 或 Float32：{unsigned}"
        : null;

    protected static string? Join(IEnumerable<string> names) => string.Join("、", names) is { Length: > 0 } text ? text : null;

    /// <summary>把这些点合并成尽量少的读取次数。</summary>
    protected IReadOnlyList<RegisterBlock> BlocksFor(IEnumerable<string> names)
    {
        var blocks = new List<RegisterBlock>();
        foreach (var p in names.Where(Points.ContainsKey).Select(n => Points[n]).OrderBy(p => p.Address))
        {
            var end = p.Address + p.Length;
            if (blocks.Count > 0 && blocks[^1] is var last && p.Address <= last.Start + last.Count + MaxGap && end - last.Start <= MaxBlockLength)
            {
                blocks[^1] = last with { Count = (ushort)Math.Max(last.Count, end - last.Start) };
            }
            else
            {
                blocks.Add(new RegisterBlock(p.Address, (ushort)p.Length));
            }
        }

        return blocks;
    }

    /// <summary>读一个点；寄存器表没有这个点时返回 fallback。</summary>
    protected double Value(string name, IReadOnlyDictionary<int, ushort> registers, double fallback) =>
        Points.TryGetValue(name, out var p) ? p.Decode(registers) : fallback;
}
