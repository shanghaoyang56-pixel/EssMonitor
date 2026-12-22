using EssMonitor.Protocol.Can;

namespace EssMonitor.Protocol.Tests;

public sealed class AscTests
{
    [Fact]
    public void FormatsExtendedAndStandardFrames()
    {
        Assert.Equal("   1.234567 1  18010001x        Rx   d 3 01 AB FF\n",
            Asc.Line(TimeSpan.FromTicks(12_345_670), new CanFrame(0x18010001, true, [1, 0xAB, 0xFF]), false));
        Assert.Equal("   0.000000 1  123         Tx   d 0 \n", Asc.Line(TimeSpan.Zero, new CanFrame(0x123, false, []), true));
    }
}
