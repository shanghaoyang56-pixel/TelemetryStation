using System.Buffers.Binary;
using System.Text;

namespace TelemetryStation.Protocol.Payloads;

/// <summary>遥控子命令（命令字 0x10 负载的第 1 字节）。</summary>
public enum RemoteCommand : byte
{
    PayloadOn = 0x01,
    PayloadOff = 0x02,
    HeaterOn = 0x03,
    HeaterOff = 0x04,
    Reset = 0x0F,
}

/// <summary>遥控指令负载：子命令 1B + 参数（可为空）。</summary>
public readonly record struct CommandPayload(RemoteCommand SubCommand, byte[] Arguments)
{
    public CommandPayload(RemoteCommand subCommand)
        : this(subCommand, [])
    {
    }

    public byte[] Encode()
    {
        var bytes = new byte[1 + Arguments.Length];
        bytes[0] = (byte)SubCommand;
        Arguments.CopyTo(bytes, 1);
        return bytes;
    }

    public static CommandPayload Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length < 1)
        {
            throw new ProtocolException("遥控指令负载至少 1 字节");
        }

        return new CommandPayload((RemoteCommand)s[0], s[1..].ToArray());
    }
}

/// <summary>指令应答结果码。</summary>
public enum AckResult : byte
{
    Success = 0x00,
    UnknownCommand = 0x01,
    InvalidArgument = 0x02,
    Busy = 0x03,
}

/// <summary>指令应答负载（命令字 0x11）：原指令序号 uint16 + 结果码 1B。</summary>
public readonly record struct AckPayload(ushort OriginalSequence, AckResult Result)
{
    public const int Length = 3;

    public byte[] Encode()
    {
        var bytes = new byte[Length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, OriginalSequence);
        bytes[2] = (byte)Result;
        return bytes;
    }

    public static AckPayload Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length != Length)
        {
            throw new ProtocolException($"应答负载应为 {Length} 字节，实际 {s.Length} 字节");
        }

        return new AckPayload(BinaryPrimitives.ReadUInt16LittleEndian(s), (AckResult)s[2]);
    }
}

/// <summary>参数设置负载（命令字 0x20）：采样周期 uint16，单位 ms，范围 10–5000。</summary>
public readonly record struct SetParameterPayload(ushort SamplePeriodMs)
{
    public const int Length = 2;
    public const ushort MinPeriodMs = 10;
    public const ushort MaxPeriodMs = 5000;

    public bool IsValid => SamplePeriodMs is >= MinPeriodMs and <= MaxPeriodMs;

    public byte[] Encode()
    {
        var bytes = new byte[Length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, SamplePeriodMs);
        return bytes;
    }

    public static SetParameterPayload Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length != Length)
        {
            throw new ProtocolException($"参数负载应为 {Length} 字节，实际 {s.Length} 字节");
        }

        return new SetParameterPayload(BinaryPrimitives.ReadUInt16LittleEndian(s));
    }
}

/// <summary>设备告警负载（命令字 0x7F）：告警码 1B + 描述长度 1B + UTF-8 描述。</summary>
public readonly record struct DeviceAlarmPayload(byte Code, string Description)
{
    public byte[] Encode()
    {
        var text = Encoding.UTF8.GetBytes(Description);
        if (text.Length > byte.MaxValue)
        {
            throw new ProtocolException("告警描述超过 255 字节");
        }

        var bytes = new byte[2 + text.Length];
        bytes[0] = Code;
        bytes[1] = (byte)text.Length;
        text.CopyTo(bytes, 2);
        return bytes;
    }

    public static DeviceAlarmPayload Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length < 2 || s.Length != 2 + s[1])
        {
            throw new ProtocolException("告警负载长度与描述长度字段不一致");
        }

        return new DeviceAlarmPayload(s[0], Encoding.UTF8.GetString(s[2..]));
    }
}
