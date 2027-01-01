using System.Globalization;
using System.IO.Ports;
using NModbus.Serial;

namespace EssMonitor.Simulator;

public static class SimulatorProgram
{
    private const string Usage = """
        EssMonitor 模拟储能柜（BMS 走 CAN，PCS 和并网点电表走 Modbus TCP）

        选项:
          --can <端口>        CAN（SLCAN over TCP）端口，默认 9200
          --serial <串口>     CAN 改走串口，如 COM4（配合 com0com 虚拟串口）
          --modbus <端口>     PCS 的 Modbus TCP 端口，默认 5020
          --meter <端口>      并网点电表的 Modbus TCP 端口，默认 5021
          --rs485 <串口[:波特率[:校验]]>
                              PCS（地址 1）和电表（地址 2）同时挂到一条 RS485 总线上，走 Modbus RTU。
                              默认 9600 无校验，校验可填 N、E、O，如 COM7:9600:E（8 位数据、1 位停止位）
          --load <kW>         厂区负荷，默认 120
          --mqtt <端口>       启动内置 MQTT 服务器代替云平台，打印收到的消息
          --dbc <文件>        BMS 使用另一份 DBC，模拟更换 BMS 厂家
          --pcs-map <文件>    PCS 使用另一份寄存器表（JSON），模拟更换 PCS 厂家
          --meter-map <文件>  电表使用另一份寄存器表（JSON）
          --soc <0-100>       初始 SOC，默认 60
          --speed <倍数>      SOC 变化加速倍数，默认 1，演示可用 60
          --corrupt <0-1>     CAN 报文损坏概率
          --fault <场景>      cell-ov | imbalance | over-temp | insulation | bms-silent | bms-partial | pcs-fault | load-drop
          --fault-after <秒>  多少秒后触发故障，默认 20
        """;

    public static async Task<int> Main(string[] args)
    {
        SimulatorOptions options;
        try
        {
            if (args.Contains("--help") || args.Contains("-h"))
            {
                Console.WriteLine(Usage);
                return 0;
            }

            options = Parse(args);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Usage);
            return 1;
        }

        var stop = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.TrySetResult();
        };

        void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        await using var host = new SimulatorHost(options, Log);
        await using var broker = options.MqttPort is { } port ? new MqttBroker(port, Log) : null;
        if (broker is not null)
        {
            await broker.StartAsync();
        }

        host.Start();
        var finished = await Task.WhenAny(stop.Task, host.Completion);
        if (finished != stop.Task && await host.Completion is { IsFaulted: true } failed)
        {
            Console.Error.WriteLine($"异常退出：{failed.Exception!.GetBaseException().Message}");
            return 2;
        }

        return 0;
    }

    public static SimulatorOptions Parse(string[] args)
    {
        var o = new SimulatorOptions();
        for (var i = 0; i < args.Length; i += 2)
        {
            var name = args[i];
            var value = i + 1 < args.Length ? args[i + 1] : throw new ArgumentException($"{name} 缺少参数值");
            int Int() => int.Parse(value, CultureInfo.InvariantCulture);
            double Num() => double.Parse(value, CultureInfo.InvariantCulture);

            o = name switch
            {
                "--can" => o with { CanPort = Int() },
                "--serial" => o with { SerialPort = value },
                "--modbus" => o with { ModbusPort = Int() },
                "--meter" => o with { MeterPort = Int() },
                "--rs485" => o with { OpenRs485 = ParseRs485(value) },
                "--load" => o with { LoadKw = Num() },
                "--mqtt" => o with { MqttPort = Int() },
                "--dbc" => o with { Dbc = Protocol.Bms.BmsProtocol.LoadExternal(value) },
                "--pcs-map" => o with { PcsMap = Protocol.Pcs.PcsRegisterMap.Load(value) },
                "--meter-map" => o with { MeterMap = Protocol.Meter.MeterRegisterMap.Load(value) },
                "--soc" => o with { InitialSoc = Num() },
                "--speed" => o with { Speed = Num() },
                "--corrupt" => o with { CorruptRate = Num() },
                "--fault-after" => o with { FaultAfterSeconds = Num() },
                "--fault" => o with
                {
                    Fault = value switch
                    {
                        "cell-ov" => FaultScenario.CellOverVoltage,
                        "imbalance" => FaultScenario.Imbalance,
                        "over-temp" => FaultScenario.OverTemperature,
                        "insulation" => FaultScenario.Insulation,
                        "bms-silent" => FaultScenario.BmsSilent,
                        "bms-partial" => FaultScenario.BmsPartial,
                        "pcs-fault" => FaultScenario.PcsFault,
                        "load-drop" => FaultScenario.LoadDrop,
                        _ => throw new ArgumentException($"未知故障场景 {value}"),
                    },
                },
                _ => throw new ArgumentException($"未知参数 {name}"),
            };
        }

        return o;
    }

    private static Func<SerialPortAdapter> ParseRs485(string text)
    {
        var parts = text.Split(':');
        var baud = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 9600;
        var parity = parts.ElementAtOrDefault(2) switch
        {
            null or "N" => Parity.None,
            "E" => Parity.Even,
            "O" => Parity.Odd,
            var other => throw new ArgumentException($"未知的校验 {other}，应为 N、E 或 O"),
        };
        return () =>
        {
            var port = new SerialPort(parts[0], baud, parity, 8, StopBits.One);
            port.Open();
            return new SerialPortAdapter(port);
        };
    }
}
