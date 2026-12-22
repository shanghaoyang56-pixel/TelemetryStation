using System.Text;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Protocol.Tests;

public sealed class FirmwarePayloadTests
{
    [Fact]
    public void Crc32MatchesStandardCheckValue() =>
        Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));

    [Fact]
    public void PayloadsRoundTrip()
    {
        var begin = new FirmwareBeginPayload(123_456, 0xDEADBEEF, "2.1.0");
        Assert.Equal(begin, FirmwareBeginPayload.Decode(begin.Encode()));

        var data = FirmwareDataPayload.Decode(new FirmwareDataPayload(1024, [1, 2, 3]).Encode());
        Assert.Equal((1024u, 3), (data.Offset, data.Data.Length));

        var reply = new FirmwareReplyPayload(7, FirmwareResult.OffsetMismatch, 2048, "1.0.0");
        Assert.Equal(reply, FirmwareReplyPayload.Decode(reply.Encode()));
    }

    [Fact]
    public void RejectsMalformedPayloads()
    {
        Assert.Throws<ProtocolException>(() => FirmwareBeginPayload.Decode(new byte[5]));
        Assert.Throws<ProtocolException>(() => FirmwareDataPayload.Decode(new byte[4]));
        Assert.Throws<ProtocolException>(() => FirmwareReplyPayload.Decode([0, 0, 0, 0, 0, 0, 0, 9, 65]));
        Assert.Throws<ProtocolException>(() => new FirmwareBeginPayload(1, 1, new string('9', 40)).Encode());
    }
}
