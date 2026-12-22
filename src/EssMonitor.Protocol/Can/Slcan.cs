using System.Globalization;
using System.Text;

namespace EssMonitor.Protocol.Can;

/// <summary>
/// SLCAN（Lawicel）文本协议：很多 USB-CAN 适配器（如 CANable）用它通过虚拟串口收发 CAN 帧。
/// 数据帧格式：t + 3 位 ID + 长度 + 数据（标准帧），T + 8 位 ID + 长度 + 数据（扩展帧），以 \r 结束。
/// </summary>
public static class Slcan
{
    /// <summary>S5 = 250 kbit/s，储能 BMS 常用波特率。</summary>
    public const string SetBitrate250K = "S5\r";
    public const string OpenChannel = "O\r";
    public const string CloseChannel = "C\r";

    /// <summary>一行的最大长度：T + 8 位 ID + 长度 + 16 位数据 + 4 位时间戳。</summary>
    public const int MaxLineLength = 1 + 8 + 1 + 16 + 4;

    public static byte[] Encode(CanFrame frame)
    {
        var maxId = frame.IsExtended ? CanFrame.MaxExtendedId : CanFrame.MaxStandardId;
        if (frame.Id > maxId)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), $"CAN ID 0x{frame.Id:X} 超出范围");
        }

        if (frame.Data.Length > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "经典 CAN 最多 8 字节数据");
        }

        var line = (frame.IsExtended ? $"T{frame.Id:X8}" : $"t{frame.Id:X3}")
                   + frame.Data.Length + Convert.ToHexString(frame.Data) + "\r";
        return Encoding.ASCII.GetBytes(line);
    }

    /// <summary>解析一行（不含结尾的 \r）。不是数据帧或格式错误时返回 false。</summary>
    public static bool TryDecode(ReadOnlySpan<char> line, out CanFrame? frame)
    {
        frame = null;
        if (line.IsEmpty || line[0] is not ('t' or 'T'))
        {
            return false;
        }

        var extended = line[0] == 'T';
        var idLength = extended ? 8 : 3;
        if (line.Length < 1 + idLength + 1 ||
            !uint.TryParse(line.Slice(1, idLength), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id) ||
            id > (extended ? CanFrame.MaxExtendedId : CanFrame.MaxStandardId))
        {
            return false;
        }

        var length = line[1 + idLength] - '0';
        if (length is < 0 or > 8)
        {
            return false;
        }

        // 适配器打开时间戳功能后，行尾会多 4 个十六进制字符。
        var payload = line[(idLength + 2)..];
        if (payload.Length != length * 2 && payload.Length != length * 2 + 4)
        {
            return false;
        }

        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            if (!byte.TryParse(payload.Slice(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out data[i]))
            {
                return false;
            }
        }

        frame = new CanFrame(id, extended, data);
        return true;
    }
}

/// <summary>
/// SLCAN 流式解析器：按 \r 切行，处理粘包和半包。非线程安全，每条连接一个实例。
/// </summary>
public sealed class SlcanParser
{
    private readonly StringBuilder _line = new(Slcan.MaxLineLength);
    private bool _skipping;

    /// <summary>格式错误、被丢弃的行数。</summary>
    public long Errors { get; private set; }

    public IReadOnlyList<CanFrame> Append(ReadOnlySpan<byte> bytes)
    {
        var frames = new List<CanFrame>();
        foreach (var b in bytes)
        {
            switch (b)
            {
                case (byte)'\r':
                    FinishLine(frames);
                    break;

                case 0x07: // BELL：适配器对命令的错误应答
                    _line.Clear();
                    _skipping = false;
                    Errors++;
                    break;

                case (byte)'\n':
                    break;

                default:
                    if (_skipping)
                    {
                        break;
                    }

                    if (_line.Length >= Slcan.MaxLineLength)
                    {
                        // 丢了 \r，两行粘成一行：整段作废，到下一个 \r 重新同步。
                        _line.Clear();
                        _skipping = true;
                        break;
                    }

                    _line.Append((char)b);
                    break;
            }
        }

        return frames;
    }

    private void FinishLine(List<CanFrame> frames)
    {
        if (_skipping)
        {
            _skipping = false;
            Errors++;
            return;
        }

        if (_line.Length == 0)
        {
            return; // 单独的 \r 是命令的成功应答
        }

        var line = _line.ToString();
        _line.Clear();

        if (Slcan.TryDecode(line, out var frame))
        {
            frames.Add(frame!);
        }
        else if (line[0] is not ('z' or 'Z' or 'V' or 'N' or 'F'))
        {
            Errors++; // z/Z 是发送确认，V/N/F 是版本、序列号、状态应答，都不算错误
        }
    }
}
