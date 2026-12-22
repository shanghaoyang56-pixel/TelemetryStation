using TelemetryStation.Core.Models;
using TelemetryStation.Protocol.Definitions;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Protocol.Tests;

public sealed class TelemetryDefinitionTests
{
    private static readonly TelemetryPayload Payload = new(123_456, -125, 7400, -1500, 1234, -500, 18000, DeviceStatus.PayloadOn);

    [Fact]
    public void DefaultDefinitionMatchesBuiltInPayload()
    {
        var definition = TelemetryDefinition.Default;
        var bytes = Payload.Encode();
        Assert.Equal(TelemetryPayload.Length, definition.PayloadLength);

        var expected = Payload.ToPoint(9, DateTimeOffset.UnixEpoch);
        var actual = definition.ToPoint(definition.Decode(bytes), 9, DateTimeOffset.UnixEpoch);
        Assert.Equal(expected.TemperatureC, actual.TemperatureC, 6);
        Assert.Equal(expected.RollDeg, actual.RollDeg, 6);
        Assert.Equal(expected.PitchDeg, actual.PitchDeg, 6);
        Assert.Equal(expected with { TemperatureC = 0, RollDeg = 0, PitchDeg = 0, YawDeg = 0 },
            actual with { TemperatureC = 0, RollDeg = 0, PitchDeg = 0, YawDeg = 0 });
    }

    [Theory]
    [InlineData(ParameterType.UInt8, false, 254)]
    [InlineData(ParameterType.Int8, false, -2)]
    [InlineData(ParameterType.UInt16, false, 0xFFFE)]
    [InlineData(ParameterType.UInt16, true, 0xFEFF)]
    [InlineData(ParameterType.Int16, true, -257)]
    [InlineData(ParameterType.UInt32, false, 0x0102FFFE)]
    [InlineData(ParameterType.Int32, true, unchecked((int)0xFEFF0201))]
    public void DecodesEveryIntegerTypeAndByteOrder(ParameterType type, bool bigEndian, double expected)
    {
        byte[] payload = [0x00, 0xFE, 0xFF, 0x02, 0x01];
        var parameter = new ParameterDefinition { Key = "x", Name = "x", Offset = 1, Type = type, BigEndian = bigEndian };
        Assert.Equal(expected, parameter.Decode(payload));
    }

    [Fact]
    public void AppliesScaleAndBias()
    {
        var parameter = new ParameterDefinition { Key = "x", Name = "x", Offset = 0, Type = ParameterType.Float32, Scale = 2, Bias = -40, Max = 0 };
        var value = parameter.Decode(BitConverter.GetBytes(12.5f));
        Assert.Equal(-15, value);
        Assert.True(parameter.IsInRange(value));
        Assert.False(parameter.IsInRange(0.1));
    }

    [Fact]
    public void RejectsShortPayload() =>
        Assert.Throws<ProtocolException>(() => TelemetryDefinition.Default.Decode(new byte[16]));

    [Theory]
    [InlineData("""{ "parameters": [] }""", "没有参数")]
    [InlineData("""{ "parameters": [ """, "格式错误")]
    [InlineData("""{ "parameters": [ { "key": "a", "name": "a", "offset": 0, "type": "UInt8" } ] }""", "缺少必需的参数")]
    [InlineData("""{ "parameters": [ { "key": "a", "name": "a", "offset": 1023, "type": "UInt16" } ] }""", "超出负载范围")]
    [InlineData("""{ "parameters": [ { "key": "a", "name": "a", "offset": 0, "type": "UInt8", "scael": 2 } ] }""", "格式错误")]
    [InlineData("""{ "parameters": [ { "key": "a", "name": "a", "offset": 0, "type": "UInt8" }, { "key": "a", "name": "b", "offset": 1, "type": "UInt8" } ] }""", "重复定义")]
    public void ReportsProblemsInDefinitionFile(string json, string expected) =>
        Assert.Contains(expected, Assert.Throws<ProtocolException>(() => TelemetryDefinition.Parse(json)).Message);
}
