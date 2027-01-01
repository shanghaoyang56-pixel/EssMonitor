using EssMonitor.Infrastructure.Modbus;
namespace EssMonitor.Infrastructure.Control;

/// <summary>并网点电表和功率限制的设置。</summary>
public sealed record GridOptions
{
    /// <summary>是否接了并网点电表。不启用时没有任何并网点限制。</summary>
    public bool Enabled { get; init; }

    public string MeterHost { get; init; } = "127.0.0.1";
    public int MeterPort { get; init; } = 5021;
    public byte MeterUnitId { get; init; } = 1;

    /// <summary>电表走 RS485 串口（Modbus RTU），不走网口。</summary>
    public bool MeterUseSerial { get; init; }

    public SerialLine MeterSerial { get; init; } = new();

    /// <summary>外部电表寄存器表（JSON），空表示用内置的。</summary>
    public string MeterMapFile { get; init; } = "";

    /// <summary>防逆流：放电功率不超过负荷，不向电网倒送。</summary>
    public bool PreventExport { get; init; } = true;

    /// <summary>需量上限（kW）：充电时从电网取电的总功率不超过它，0 为不限制。</summary>
    public double DemandLimitKw { get; init; }

    /// <summary>安全余量（kW），用来吸收负荷波动、测量误差和 PCS 损耗。</summary>
    public double MarginKw { get; init; } = 5;

    public string? Validate() =>
        !double.IsFinite(DemandLimitKw) || !double.IsFinite(MarginKw) ? "需量上限和安全余量必须是有效数字"
        : MeterPort is < 1 or > 65535 ? "电表端口应在 1–65535 之间"
        : MarginKw is < 0 or > 50 ? "安全余量应在 0–50 kW 之间"
        : DemandLimitKw < 0 || (DemandLimitKw > 0 && DemandLimitKw <= MarginKw) ? "需量上限应大于安全余量，填 0 表示不限制"
        : null;
}

/// <summary>
/// 并网点功率限制：防逆流和需量控制。只收窄储能的功率，不会主动要求充放电。
/// </summary>
/// <remarks>
/// 负荷 = 并网点功率（取电为正）+ PCS 功率（放电为正）。
/// 放电上限 = 负荷 − 余量；充电上限 = 需量上限 − 余量 − 负荷。
/// 上限收紧时立即生效，放宽时按固定速率慢慢放开：电表和 PCS 的读数不是同一时刻的，功率变化时算出的负荷会短暂偏大，
/// 如果马上跟着放开，就会来回振荡。
/// </remarks>
public sealed class GridLimiter
{
    private const double ReleaseKwPerSecond = 10;
    private double? _dischargeCap;
    private double? _chargeCap;

    public GridOptions Options { get; set; } = new();

    /// <param name="loadKw">当前负荷；null 表示电表或 PCS 数据不可用，此时按最保守的 0 处理。</param>
    /// <param name="elapsed">距上次调用的时间，用于计算放开的幅度。</param>
    public PowerLimit Limit(double requestedKw, double? loadKw, TimeSpan elapsed)
    {
        var o = Options;
        var release = ReleaseKwPerSecond * Math.Clamp(elapsed.TotalSeconds, 0, 1);
        _dischargeCap = o.PreventExport ? Next(_dischargeCap, loadKw - o.MarginKw, release) : null;
        _chargeCap = o.DemandLimitKw > 0 ? Next(_chargeCap, o.DemandLimitKw - o.MarginKw - loadKw, release) : null;

        if (requestedKw > 0 && _dischargeCap is { } discharge && requestedKw > discharge)
        {
            var limited = Floor(discharge);
            return new PowerLimit(limited, loadKw is null ? "电表数据不可用，为防止逆流禁止放电" : $"防逆流：负荷 {loadKw:0.0} kW，放电限到 {limited:0.0} kW");
        }

        if (requestedKw < 0 && _chargeCap is { } charge && -requestedKw > charge)
        {
            var limited = Floor(charge);
            return new PowerLimit(-limited, loadKw is null ? "电表数据不可用，为防止超需量禁止充电" : $"需量控制：负荷 {loadKw:0.0} kW，充电限到 {limited:0.0} kW");
        }

        return new PowerLimit(requestedKw, null);
    }

    private static double Next(double? cap, double? target, double release)
    {
        var limit = Math.Max(0, target ?? 0);
        return cap is { } previous ? Math.Min(limit, previous + release) : limit;
    }

    /// <summary>向下取到 0.1 kW（寄存器精度）。</summary>
    private static double Floor(double kw) => Math.Floor(kw * 10) / 10;
}
