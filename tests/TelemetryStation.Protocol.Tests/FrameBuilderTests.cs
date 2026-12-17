namespace TelemetryStation.Protocol.Tests;

public class FrameBuilderTests
{
    [Fact]
    public void HeartbeatLayout()
    {
        var frame = FrameBuilder.Build(CommandCode.Heartbeat, sequence: 1, payload: []);

        Assert.Equal(ProtocolConstants.Overhead, frame.Length);
        Assert.Equal(new byte[] { 0xEB, 0x90, 0x01, 0x02, 0x01, 0x00, 0x00, 0x00 }, frame[..8]);

        var crc = Crc16Modbus.Compute(frame.AsSpan(2, 6));
        Assert.Equal((byte)(crc & 0xFF), frame[8]);
        Assert.Equal((byte)(crc >> 8), frame[9]);
    }

    [Fact]
    public void LengthAndSequenceAreLittleEndian()
    {
        var payload = new byte[300];
        var frame = FrameBuilder.Build(CommandCode.Telemetry, sequence: 0x1234, payload: payload);

        Assert.Equal(0x34, frame[4]);
        Assert.Equal(0x12, frame[5]);
        Assert.Equal(300 & 0xFF, frame[6]);
        Assert.Equal(300 >> 8, frame[7]);
        Assert.Equal(ProtocolConstants.Overhead + 300, frame.Length);
    }

    [Fact]
    public void PayloadTooLongThrows()
    {
        var payload = new byte[ProtocolConstants.MaxPayloadLength + 1];
        Assert.Throws<ArgumentOutOfRangeException>(
            () => FrameBuilder.Build(CommandCode.Telemetry, 0, payload));
    }
}
