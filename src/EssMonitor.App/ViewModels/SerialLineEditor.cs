using System.IO.Ports;
using CommunityToolkit.Mvvm.ComponentModel;
using EssMonitor.Infrastructure.Modbus;

namespace EssMonitor.App.ViewModels;

public sealed record ParityOption(string Name, Parity Value);

/// <summary>编辑一组 RS485 串口参数。PCS 和电表各一份。</summary>
public sealed partial class SerialLineEditor(SerialLine line, string[] ports) : ObservableObject
{
    public string[] Ports { get; } = ports;

    public IReadOnlyList<int> BaudRates { get; } = [2400, 4800, 9600, 19200, 38400, 57600, 115200];

    public IReadOnlyList<ParityOption> Parities { get; } = [new("无校验", Parity.None), new("偶校验", Parity.Even), new("奇校验", Parity.Odd)];

    public IReadOnlyList<int> StopBitOptions { get; } = [1, 2];

    [ObservableProperty]
    private string _port = line.Port;

    [ObservableProperty]
    private int _baudRate = line.BaudRate;

    [ObservableProperty]
    private Parity _parity = line.Parity;

    [ObservableProperty]
    private int _stopBits = line.StopBits;

    public SerialLine Build() => new() { Port = Port.Trim(), BaudRate = BaudRate, Parity = Parity, StopBits = StopBits };
}
