using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EssMonitor.Core.Models;
using EssMonitor.Protocol.Bms;
using EssMonitor.Protocol.Can;

namespace EssMonitor.Simulator;

/// <summary>
/// 模拟"BMS + USB-CAN 适配器"：在 TCP 或串口上说 SLCAN 协议，按真实 BMS 的周期发报文，并响应 EMS_Control 命令。
/// </summary>
public sealed class BmsCanServer(BatteryPlant plant, Action<string> log, double corruptRate = 0, DbcDatabase? customDbc = null)
{
    private readonly DbcDatabase _dbc = customDbc ?? BmsProtocol.Dbc;
    private readonly Random _random = new(3);
    private byte _life;

    public async Task RunTcpAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            client.NoDelay = true;
            log($"CAN 通道已连接：{client.Client.RemoteEndPoint as IPEndPoint}");
            await RunSessionAsync(client.GetStream(), ct);
            log("CAN 通道已断开，等待重连");
        }
    }

    public async Task RunSerialAsync(string portName, int baudRate, CancellationToken ct)
    {
        using var port = new SerialPort(portName, baudRate);
        port.Open();
        await using var closeOnCancel = ct.Register(port.Close); // 串口的 ReadAsync 不响应取消，只能靠关闭来打断
        log($"CAN 通道：串口 {portName} @ {baudRate}");
        await RunSessionAsync(port.BaseStream, ct);
    }

    private async Task RunSessionAsync(Stream stream, CancellationToken ct)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var writeLock = new SemaphoreSlim(1, 1);
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task WriteAsync(byte[] bytes)
        {
            await writeLock.WaitAsync(session.Token);
            try
            {
                await stream.WriteAsync(bytes, session.Token);
            }
            finally
            {
                writeLock.Release();
            }
        }

        var reader = ReadLoopAsync(stream, WriteAsync, opened, session.Token);
        var sender = SendLoopAsync(WriteAsync, opened.Task, session.Token);
        await Task.WhenAny(reader, sender);
        await session.CancelAsync();
        try
        {
            await Task.WhenAll(reader, sender);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 连接断开或程序退出
        }
    }

    private async Task ReadLoopAsync(Stream stream, Func<byte[], Task> write, TaskCompletionSource opened, CancellationToken ct)
    {
        var buffer = new byte[512];
        var line = new StringBuilder();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                return;
            }

            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != '\r')
                {
                    line.Append((char)buffer[i]);
                    continue;
                }

                var text = line.ToString();
                line.Clear();
                if (Slcan.TryDecode(text, out var frame))
                {
                    await write("Z\r"u8.ToArray());
                    await HandleFrameAsync(frame!, write);
                }
                else if (text == "O")
                {
                    opened.TrySetResult();
                    await write("\r"u8.ToArray());
                }
                else if (text.StartsWith('S') || text is "C" or "")
                {
                    await write("\r"u8.ToArray());
                }
                else
                {
                    await write([0x07]);
                }
            }
        }
    }

    private async Task HandleFrameAsync(CanFrame frame, Func<byte[], Task> write)
    {
        if (_dbc.Find(frame) is not { Name: "EMS_Control" } message)
        {
            return;
        }

        var values = message.Decode(frame);
        var command = (BmsCommand)(byte)values["Command"];
        var outcome = command switch
        {
            BmsCommand.CloseContactor => plant.SetContactor(true),
            BmsCommand.OpenContactor => plant.SetContactor(false),
            BmsCommand.ClearFault => plant.ClearFault(),
            _ => BmsCommandOutcome.Rejected,
        };
        log($"BMS 命令 {command}：{outcome}");

        if (plant.Scenario != FaultScenario.BmsSilent)
        {
            await write(Slcan.Encode(_dbc["BMS_CommandAck"].Encode(
                ("Command", (byte)command), ("Sequence", values["Sequence"]), ("Result", outcome == BmsCommandOutcome.Accepted ? 0 : 1))));
        }
    }

    /// <summary>发送周期：状态 100 ms；极值、告警 500 ms；限流、全部电芯和温度 1 s。</summary>
    private async Task SendLoopAsync(Func<byte[], Task> write, Task opened, CancellationToken ct)
    {
        await opened.WaitAsync(ct);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        for (var tick = 0; await timer.WaitForNextTickAsync(ct); tick++)
        {
            if (plant.Scenario == FaultScenario.BmsSilent)
            {
                continue;
            }

            foreach (var frame in BuildFrames(plant.GetBms(), tick))
            {
                var bytes = Slcan.Encode(frame);
                if (corruptRate > 0 && _random.NextDouble() < corruptRate)
                {
                    bytes[_random.Next(1, bytes.Length - 1)] = (byte)'?';
                }

                await write(bytes);
            }
        }
    }

    private IEnumerable<CanFrame> BuildFrames(BmsSnapshot s, int tick)
    {
        var dbc = _dbc;
        yield return dbc["BMS_Status"].Encode(
            ("PackVoltage", s.Voltage), ("PackCurrent", s.Current), ("Soc", s.Soc), ("State", (int)s.State),
            ("ContactorClosed", s.ContactorClosed ? 1 : 0), ("Soh", s.Soh), ("LifeCounter", _life++));

        if (tick % 5 == 0 && plant.Scenario != FaultScenario.BmsPartial)
        {
            yield return dbc["BMS_Extremes"].Encode(
                ("MaxCellVoltage", s.MaxCellMv), ("MinCellVoltage", s.MinCellMv),
                ("MaxCellIndex", s.MaxCellIndex), ("MinCellIndex", s.MinCellIndex),
                ("MaxTemperature", s.MaxTemperature), ("MinTemperature", s.MinTemperature));
            yield return dbc["BMS_Alarm"].Encode(("Faults", (int)s.Faults), ("Insulation", s.InsulationKohm));
        }

        if (tick % 10 != 0)
        {
            yield break;
        }

        yield return dbc["BMS_Limits"].Encode(
            ("MaxChargeCurrent", s.MaxChargeCurrent), ("MaxDischargeCurrent", s.MaxDischargeCurrent),
            ("MaxChargeVoltage", 864), ("MinDischargeVoltage", 672));

        var cells = s.CellsMv.ToArray();
        for (var i = 0; i < BmsProtocol.CellFrameCount; i++)
        {
            yield return BmsProtocol.EncodeCells(i, cells);
        }

        var temperatures = s.Temperatures.ToArray();
        for (var i = 0; i < BmsProtocol.TemperatureFrameCount; i++)
        {
            yield return BmsProtocol.EncodeTemperatures(i, temperatures);
        }
    }
}
