using TelemetryStation.Core.Models;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Protocol.Tests;

public class PayloadTests
{
    [Fact]
    public void TelemetryRoundTripAndUnitConversion()
    {
        var payload = new TelemetryPayload(
            TimestampMs: 123456,
            TemperatureDeciC: -125,     // -12.5 °C
            VoltageMv: 28000,
            CurrentMa: -1500,
            RollCentiDeg: 1234,         // 12.34°
            PitchCentiDeg: -500,
            YawCentiDeg: 18000,
            Status: DeviceStatus.PayloadOn | DeviceStatus.LowVoltage);

        var bytes = payload.Encode();
        Assert.Equal(TelemetryPayload.Length, bytes.Length);

        var decoded = TelemetryPayload.Decode(bytes);
        Assert.Equal(payload, decoded);

        var point = decoded.ToPoint(sequence: 1, receivedAt: DateTimeOffset.UnixEpoch);
        Assert.Equal(-12.5, point.TemperatureC, 6);
        Assert.Equal(12.34, point.RollDeg, 6);
        Assert.Equal(180.0, point.YawDeg, 6);
        Assert.True(point.Status.HasFlag(DeviceStatus.LowVoltage));
    }

    [Fact]
    public void TelemetryWrongLengthThrows()
    {
        Assert.Throws<ProtocolException>(() => TelemetryPayload.Decode(new byte[16]));
    }

    [Fact]
    public void AckRoundTrip()
    {
        var ack = new AckPayload(0xBEEF, AckResult.InvalidArgument);
        Assert.Equal(ack, AckPayload.Decode(ack.Encode()));
    }

    [Fact]
    public void CommandRoundTrip()
    {
        var cmd = new CommandPayload(RemoteCommand.Reset, [0x01, 0x02]);
        var decoded = CommandPayload.Decode(cmd.Encode());
        Assert.Equal(cmd.SubCommand, decoded.SubCommand);
        Assert.Equal(cmd.Arguments, decoded.Arguments);
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(5000, true)]
    [InlineData(5001, false)]
    public void SetParameterRange(ushort period, bool valid)
    {
        var p = SetParameterPayload.Decode(new SetParameterPayload(period).Encode());
        Assert.Equal(valid, p.IsValid);
    }

    [Fact]
    public void AlarmRoundTripUtf8()
    {
        var alarm = new DeviceAlarmPayload(0x05, "电池温度过高");
        Assert.Equal(alarm, DeviceAlarmPayload.Decode(alarm.Encode()));
    }
}
