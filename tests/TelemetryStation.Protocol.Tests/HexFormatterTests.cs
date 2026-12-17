namespace TelemetryStation.Protocol.Tests;

public class HexFormatterTests
{
    [Fact]
    public void FormatsWithSpaces()
    {
        Assert.Equal("EB 90 01 0A FF", HexFormatter.Format([0xEB, 0x90, 0x01, 0x0A, 0xFF]));
    }

    [Fact]
    public void EmptyInput()
    {
        Assert.Equal(string.Empty, HexFormatter.Format([]));
    }

    [Fact]
    public void TruncatesLongInput()
    {
        Assert.Equal("00 01 …(+3)", HexFormatter.Format([0, 1, 2, 3, 4], maxBytes: 2));
    }
}
