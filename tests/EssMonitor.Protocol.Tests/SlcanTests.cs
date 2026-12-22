using System.Text;
using EssMonitor.Protocol.Can;

namespace EssMonitor.Protocol.Tests;

public class SlcanTests
{
    [Fact]
    public void EncodesStandardAndExtendedFrames()
    {
        Assert.Equal("t1232AABB\r", Encoding.ASCII.GetString(Slcan.Encode(new CanFrame(0x123, false, [0xAA, 0xBB]))));
        Assert.Equal("T180100011FF\r", Encoding.ASCII.GetString(Slcan.Encode(new CanFrame(0x18010001, true, [0xFF]))));
        Assert.Equal("t7FF0\r", Encoding.ASCII.GetString(Slcan.Encode(new CanFrame(0x7FF, false, []))));
    }

    [Fact]
    public void RejectsInvalidFramesOnEncode()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Slcan.Encode(new CanFrame(0x800, false, [])));
        Assert.Throws<ArgumentOutOfRangeException>(() => Slcan.Encode(new CanFrame(1, false, new byte[9])));
    }

    [Theory]
    [InlineData("")]
    [InlineData("t12")]          // ID 不完整
    [InlineData("t1239")]        // 长度 9 非法
    [InlineData("t1232AAB")]     // 数据少半个字节
    [InlineData("t1232AAZZ")]    // 非十六进制
    [InlineData("T2000000000")]  // 超过 29 位
    [InlineData("t8000")]        // 标准帧超过 11 位
    public void InvalidLinesAreRejected(string line)
    {
        Assert.False(Slcan.TryDecode(line, out _));
    }

    [Fact]
    public void TimestampSuffixIsAccepted()
    {
        Assert.True(Slcan.TryDecode("t1232AABB1F40", out var frame));
        Assert.Equal([0xAA, 0xBB], frame!.Data);
    }

    [Fact]
    public void ParserHandlesStickyAndSplitPackets()
    {
        var parser = new SlcanParser();
        var bytes = Encoding.ASCII.GetBytes("t1232AABB\rT180100011FF\r");

        Assert.Empty(parser.Append(bytes.AsSpan(0, 5)));
        var frames = parser.Append(bytes.AsSpan(5));

        Assert.Equal([0x123u, 0x18010001u], frames.Select(f => f.Id));
    }

    [Fact]
    public void AcksAreIgnoredAndErrorsAreCounted()
    {
        var parser = new SlcanParser();
        var frames = parser.Append(Encoding.ASCII.GetBytes("\rZ\rz\rgarbage\rt1230\r"));

        Assert.Single(frames);
        Assert.Equal(1, parser.Errors);
    }

    [Fact]
    public void LostTerminatorOnlyDropsTheMergedLines()
    {
        var parser = new SlcanParser();
        // 前两帧之间的 \r 丢了
        var frames = parser.Append(Encoding.ASCII.GetBytes("T1801000181122334455667788T1801000181122334455667788\rt1230\r"));

        Assert.Equal(0x123u, Assert.Single(frames).Id);
        Assert.Equal(1, parser.Errors);
    }

    [Fact]
    public void RandomSplitsRecoverEveryFrame()
    {
        var random = new Random(7);
        var sent = Enumerable.Range(0, 1000).Select(_ =>
        {
            var data = new byte[random.Next(0, 9)];
            random.NextBytes(data);
            var extended = random.Next(2) == 0;
            return new CanFrame((uint)random.Next(0, extended ? 0x1FFFFFFF : 0x7FF), extended, data);
        }).ToList();
        var stream = sent.SelectMany(Slcan.Encode).ToArray();

        var parser = new SlcanParser();
        var received = new List<CanFrame>();
        for (var offset = 0; offset < stream.Length;)
        {
            var size = Math.Min(random.Next(1, 50), stream.Length - offset);
            received.AddRange(parser.Append(stream.AsSpan(offset, size)));
            offset += size;
        }

        Assert.Equal(sent.Select(f => f.ToString()), received.Select(f => f.ToString()));
        Assert.Equal(0, parser.Errors);
    }
}
