using System.Collections.Concurrent;
using EssMonitor.Core;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Can;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Can;
using Microsoft.Extensions.Logging;

namespace EssMonitor.Infrastructure.Bms;

public sealed record CanStatistics(long Received, long Lost, long ParseErrors)
{
    public double ReceiveRate => Received + Lost == 0 ? 1 : (double)Received / (Received + Lost);
}

/// <summary>
/// BMS 客户端：把分散在多个 CAN 报文里的数据拼成一份完整快照，并负责下发命令。
/// 3 秒没收到状态报文判定离线，同时主动重连一次（连接可能处于"半开"状态）。
/// </summary>
public sealed class BmsClient : IDisposable
{
    public static readonly TimeSpan OfflineTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 状态报文正常，但限流、极值、告警报文超过这个时间没有更新，数据就不能再用于控制和保护。
    /// 这几种报文最慢 1 秒一帧，5 秒允许偶尔丢几帧。
    /// </summary>
    public static readonly TimeSpan DataTimeout = TimeSpan.FromSeconds(5);

    [Flags]
    private enum Parts
    {
        None = 0,
        Status = 1,
        Limits = 2,
        Extremes = 4,
        Alarm = 8,
        All = Status | Limits | Extremes | Alarm,
    }

    private static readonly (Parts Part, string Message)[] MonitoredParts =
        [(Parts.Limits, "BMS_Limits"), (Parts.Extremes, "BMS_Extremes"), (Parts.Alarm, "BMS_Alarm")];

    private readonly Dictionary<Parts, long> _partTimes = MonitoredParts.ToDictionary(p => p.Part, _ => 0L);
    private readonly ICanBus _bus;
    private readonly DbcDatabase _dbc;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly ushort[] _cells = new ushort[PackLayout.CellCount];
    private readonly double[] _temperatures = new double[PackLayout.TemperatureCount];
    private readonly ConcurrentDictionary<byte, TaskCompletionSource<BmsAckResult>> _pending = new();

    private BmsSnapshot _state = new();
    private Parts _parts;
    private long _lastStatus;
    private byte? _lastLife;
    private long _received;
    private long _lost;
    private int _sequence;

    public BmsClient(ICanBus bus, ILogger logger, TimeProvider? time = null, DbcDatabase? dbc = null)
    {
        _dbc = dbc ?? BmsProtocol.Dbc;
        _bus = bus;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        Array.Fill(_temperatures, double.NaN);
        _bus.FrameReceived += OnFrame;
    }

    public bool IsOnline
    {
        get
        {
            var last = Interlocked.Read(ref _lastStatus);
            return last != 0 && _time.GetElapsedTime(last) < OfflineTimeout;
        }
    }

    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(1);

    public BmsSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return _state with
            {
                CellsMv = (ushort[])_cells.Clone(),
                Temperatures = (double[])_temperatures.Clone(),
                IsComplete = _parts == Parts.All && MissingMessages is null,
            };
        }
    }

    /// <summary>BMS 在线，但超过 DataTimeout 没收到的报文名；没有则为 null。</summary>
    public string? MissingMessages
    {
        get
        {
            lock (_lock)
            {
                var missing = IsOnline
                    ? MonitoredParts.Where(p => _time.GetElapsedTime(_partTimes[p.Part]) >= DataTimeout).Select(p => p.Message).ToList()
                    : [];
                return missing.Count == 0 ? null : string.Join("、", missing);
            }
        }
    }

    /// <summary>状态报文带 0–255 循环的生命计数，跳号就是丢帧。</summary>
    public CanStatistics GetStatistics()
    {
        lock (_lock)
        {
            return new CanStatistics(_received, _lost, _bus.ParseErrors);
        }
    }

    /// <summary>由主循环定期调用：离线时触发重连，并清掉旧数据，避免用过期数据做控制。</summary>
    public void CheckTimeout()
    {
        lock (_lock)
        {
            if (_lastStatus == 0 || _time.GetElapsedTime(_lastStatus) < OfflineTimeout || _parts == Parts.None)
            {
                return;
            }

            _parts = Parts.None;
            _lastLife = null;
        }

        _logger.LogWarning("BMS 超过 {Seconds} 秒没有数据，重连 CAN", OfflineTimeout.TotalSeconds);
        _bus.Reconnect();
    }

    /// <summary>发送命令并等应答，按序号匹配；超时重发，最多 3 次。返回 null 表示一直没有应答。</summary>
    public async Task<BmsAckResult?> SendCommandAsync(BmsCommand command, CancellationToken ct = default)
    {
        var sequence = (byte)Interlocked.Increment(ref _sequence);
        var tcs = new TaskCompletionSource<BmsAckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[sequence] = tcs;
        var frame = _dbc["EMS_Control"].Encode(("Command", (byte)command), ("Sequence", sequence));
        try
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await _bus.SendAsync(frame, ct);
                    return await tcs.Task.WaitAsync(CommandTimeout, ct);
                }
                catch (Exception ex) when (ex is TimeoutException or IOException)
                {
                    _logger.LogWarning("BMS 命令 {Command} 第 {Attempt} 次失败：{Message}", command, attempt, ex.Message);
                }
            }

            return null;
        }
        finally
        {
            _pending.TryRemove(sequence, out _);
        }
    }

    public void Dispose() => _bus.FrameReceived -= OnFrame;

    private void OnFrame(CanFrame frame)
    {
        lock (_lock)
        {
            if (BmsProtocol.TryDecodeCells(frame, _cells) || BmsProtocol.TryDecodeTemperatures(frame, _temperatures))
            {
                return;
            }

            if (_dbc.Find(frame) is not { } message || frame.Data.Length < message.Length)
            {
                return; // 总线上可能有其他设备的报文
            }

            var v = message.Decode(frame);
            switch (message.Name)
            {
                case "BMS_Status":
                    if (!IsOnline)
                    {
                        // 刚上线：旧数据作废，其他报文从现在开始计时。
                        _parts = Parts.None;
                        foreach (var (part, _) in MonitoredParts)
                        {
                            _partTimes[part] = _time.GetTimestamp();
                        }
                    }

                    TrackLife((byte)v["LifeCounter"]);
                    Interlocked.Exchange(ref _lastStatus, _time.GetTimestamp());
                    _state = _state with
                    {
                        Time = _time.GetUtcNow(),
                        Voltage = v["PackVoltage"],
                        Current = v["PackCurrent"],
                        Soc = v["Soc"],
                        Soh = v["Soh"],
                        State = (BmsState)(byte)v["State"],
                        ContactorClosed = v["ContactorClosed"] != 0,
                    };
                    _parts |= Parts.Status;
                    break;

                case "BMS_Limits":
                    _state = _state with { MaxChargeCurrent = v["MaxChargeCurrent"], MaxDischargeCurrent = v["MaxDischargeCurrent"] };
                    Received(Parts.Limits);
                    break;

                case "BMS_Extremes":
                    _state = _state with
                    {
                        MaxCellMv = (int)v["MaxCellVoltage"],
                        MinCellMv = (int)v["MinCellVoltage"],
                        MaxCellIndex = (int)v["MaxCellIndex"],
                        MinCellIndex = (int)v["MinCellIndex"],
                        MaxTemperature = v["MaxTemperature"],
                        MinTemperature = v["MinTemperature"],
                    };
                    Received(Parts.Extremes);
                    break;

                case "BMS_Alarm":
                    _state = _state with { Faults = (BmsFaults)(byte)v["Faults"], InsulationKohm = v["Insulation"] };
                    Received(Parts.Alarm);
                    break;

                case "BMS_CommandAck":
                    if (_pending.TryGetValue((byte)v["Sequence"], out var tcs))
                    {
                        tcs.TrySetResult((BmsAckResult)(byte)v["Result"]);
                    }

                    break;
            }
        }
    }

    private void Received(Parts part)
    {
        _parts |= part;
        _partTimes[part] = _time.GetTimestamp();
    }

    private void TrackLife(byte life)
    {
        _received++;
        if (_lastLife is { } last)
        {
            var gap = (byte)(life - last); // byte 运算自动处理 255 → 0 回绕
            if (gap > 1)
            {
                _lost += gap - 1;
            }
        }

        _lastLife = life;
    }
}
