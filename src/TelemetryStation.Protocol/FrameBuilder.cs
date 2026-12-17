using System.Buffers.Binary;

namespace TelemetryStation.Protocol;

/// <summary>
/// 组帧：EB 90 | 版本 | 命令字 | 序号(LE) | 长度(LE) | 负载 | CRC16(LE)。
/// CRC 覆盖从版本到负载末尾，不含帧头。
/// </summary>
public static class FrameBuilder
{
    public static byte[] Build(CommandCode command, ushort sequence, ReadOnlySpan<byte> payload)
        => Build(ProtocolConstants.CurrentVersion, command, sequence, payload);

    public static byte[] Build(byte version, CommandCode command, ushort sequence, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ProtocolConstants.MaxPayloadLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payload), $"负载长度 {payload.Length} 超过上限 {ProtocolConstants.MaxPayloadLength}");
        }

        var frame = new byte[ProtocolConstants.Overhead + payload.Length];
        var span = frame.AsSpan();

        span[0] = ProtocolConstants.Header0;
        span[1] = ProtocolConstants.Header1;
        span[2] = version;
        span[3] = (byte)command;
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], (ushort)payload.Length);
        payload.CopyTo(span[ProtocolConstants.HeaderLength..]);

        var crcEnd = ProtocolConstants.HeaderLength + payload.Length;
        var crc = Crc16Modbus.Compute(span[2..crcEnd]);
        BinaryPrimitives.WriteUInt16LittleEndian(span[crcEnd..], crc);

        return frame;
    }

    public static byte[] Build(Frame frame) => Build(frame.Version, frame.Command, frame.Sequence, frame.Payload);
}
