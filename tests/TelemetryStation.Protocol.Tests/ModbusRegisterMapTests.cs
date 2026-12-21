using TelemetryStation.Core.Models;
using TelemetryStation.Protocol.Modbus;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Protocol.Tests;

public class ModbusRegisterMapTests
{
    private static readonly TelemetryPayload Sample = new(
        TimestampMs: 0x0012_3456,
        TemperatureDeciC: -125,
        VoltageMv: 7400,
        CurrentMa: -300,
        RollCentiDeg: -1234,
        PitchCentiDeg: 567,
        YawCentiDeg: -17999,
        Status: DeviceStatus.PayloadOn | DeviceStatus.AttitudeAbnormal);

    [Fact]
    public void RoundTrip()
    {
        var registers = new ushort[ModbusRegisterMap.BlockLength];
        ModbusRegisterMap.EncodeTelemetry(Sample, sequence: 65535, registers);

        var (payload, sequence) = ModbusRegisterMap.DecodeTelemetry(registers);

        Assert.Equal(Sample, payload);
        Assert.Equal(65535, sequence);
    }

    [Fact]
    public void TimestampIsHighWordFirst()
    {
        var registers = new ushort[ModbusRegisterMap.BlockLength];
        ModbusRegisterMap.EncodeTelemetry(Sample, 0, registers);

        Assert.Equal(0x0012, registers[0]);
        Assert.Equal(0x3456, registers[1]);
    }

    [Fact]
    public void NegativeValuesUseTwosComplement()
    {
        var registers = new ushort[ModbusRegisterMap.BlockLength];
        ModbusRegisterMap.EncodeTelemetry(Sample, 0, registers);

        Assert.Equal(0xFF83, registers[2]); // -125
        Assert.Equal(unchecked((ushort)(short)-17999), registers[7]);
    }

    [Fact]
    public void ShortBlockThrows()
    {
        Assert.Throws<ProtocolException>(() => ModbusRegisterMap.DecodeTelemetry(new ushort[5]));
        Assert.Throws<ArgumentException>(() => ModbusRegisterMap.EncodeTelemetry(Sample, 0, new ushort[5]));
    }
}
