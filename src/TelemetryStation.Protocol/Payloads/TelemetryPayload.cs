using System.Buffers.Binary;
using TelemetryStation.Core.Models;

namespace TelemetryStation.Protocol.Payloads;

/// <summary>
/// 遥测负载（命令字 0x01），固定 17 字节，小端序：
/// 时间戳 uint32(ms) | 温度 int16(×0.1°C) | 电压 uint16(mV) | 电流 int16(mA) |
/// 滚转/俯仰/偏航 int16(×0.01°) | 状态位 uint8。
/// </summary>
public readonly record struct TelemetryPayload(
    uint TimestampMs,
    short TemperatureDeciC,
    ushort VoltageMv,
    short CurrentMa,
    short RollCentiDeg,
    short PitchCentiDeg,
    short YawCentiDeg,
    DeviceStatus Status)
{
    public const int Length = 17;

    public byte[] Encode()
    {
        var bytes = new byte[Length];
        var s = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..], TimestampMs);
        BinaryPrimitives.WriteInt16LittleEndian(s[4..], TemperatureDeciC);
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..], VoltageMv);
        BinaryPrimitives.WriteInt16LittleEndian(s[8..], CurrentMa);
        BinaryPrimitives.WriteInt16LittleEndian(s[10..], RollCentiDeg);
        BinaryPrimitives.WriteInt16LittleEndian(s[12..], PitchCentiDeg);
        BinaryPrimitives.WriteInt16LittleEndian(s[14..], YawCentiDeg);
        s[16] = (byte)Status;
        return bytes;
    }

    public static TelemetryPayload Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length != Length)
        {
            throw new ProtocolException($"遥测负载应为 {Length} 字节，实际 {s.Length} 字节");
        }

        return new TelemetryPayload(
            BinaryPrimitives.ReadUInt32LittleEndian(s[0..]),
            BinaryPrimitives.ReadInt16LittleEndian(s[4..]),
            BinaryPrimitives.ReadUInt16LittleEndian(s[6..]),
            BinaryPrimitives.ReadInt16LittleEndian(s[8..]),
            BinaryPrimitives.ReadInt16LittleEndian(s[10..]),
            BinaryPrimitives.ReadInt16LittleEndian(s[12..]),
            BinaryPrimitives.ReadInt16LittleEndian(s[14..]),
            (DeviceStatus)s[16]);
    }

    /// <summary>换算成工程单位。</summary>
    public TelemetryPoint ToPoint(ushort sequence, DateTimeOffset receivedAt) => new(
        TimestampMs,
        receivedAt,
        sequence,
        TemperatureDeciC / 10.0,
        VoltageMv,
        CurrentMa,
        RollCentiDeg / 100.0,
        PitchCentiDeg / 100.0,
        YawCentiDeg / 100.0,
        Status);
}
