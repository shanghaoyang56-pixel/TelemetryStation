using System.Buffers.Binary;
using System.Text;

namespace TelemetryStation.Protocol.Payloads;

public enum FirmwareResult : byte
{
    Ok = 0x00,

    /// <summary>数据块的偏移不是下位机期望的位置，应答里的 NextOffset 给出正确位置。</summary>
    OffsetMismatch = 0x01,

    /// <summary>整包 CRC-32 不对，下位机已丢弃收到的数据。</summary>
    ChecksumError = 0x02,

    /// <summary>参数非法，如大小为 0 或超过存储空间。</summary>
    InvalidArgument = 0x03,

    /// <summary>没有正在进行的升级（比如下位机刚重启过），需要重新开始。</summary>
    NotStarted = 0x04,
}

/// <summary>升级开始（0x30）：总大小 uint32 + 整包 CRC-32 uint32 + 版本号（长度 1B + UTF-8）。</summary>
public sealed record FirmwareBeginPayload(uint Size, uint Crc32, string Version)
{
    public byte[] Encode()
    {
        var bytes = new byte[8 + VersionText.EncodedLength(Version)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, Size);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), Crc32);
        VersionText.Write(bytes.AsSpan(8), Version);
        return bytes;
    }

    public static FirmwareBeginPayload Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length < 9)
        {
            throw new ProtocolException("升级开始负载长度不足");
        }

        return new FirmwareBeginPayload(BinaryPrimitives.ReadUInt32LittleEndian(s),
            BinaryPrimitives.ReadUInt32LittleEndian(s[4..]), VersionText.Read(s[8..]));
    }
}

/// <summary>数据块（0x31）：偏移 uint32 + 数据（1–512 字节）。</summary>
public sealed record FirmwareDataPayload(uint Offset, byte[] Data)
{
    public const int MaxBlockSize = 512;

    public byte[] Encode()
    {
        var bytes = new byte[4 + Data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, Offset);
        Data.CopyTo(bytes, 4);
        return bytes;
    }

    public static FirmwareDataPayload Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length is < 5 or > 4 + MaxBlockSize)
        {
            throw new ProtocolException("固件数据块长度不正确");
        }

        return new FirmwareDataPayload(BinaryPrimitives.ReadUInt32LittleEndian(s), s[4..].ToArray());
    }
}

/// <summary>
/// 升级应答（0x3F）：原帧序号 uint16 + 结果码 1B + 下一个期望偏移 uint32 + 当前运行版本（长度 1B + UTF-8）。
/// </summary>
public sealed record FirmwareReplyPayload(ushort OriginalSequence, FirmwareResult Result, uint NextOffset, string Version)
{
    public byte[] Encode()
    {
        var bytes = new byte[7 + VersionText.EncodedLength(Version)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, OriginalSequence);
        bytes[2] = (byte)Result;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(3), NextOffset);
        VersionText.Write(bytes.AsSpan(7), Version);
        return bytes;
    }

    public static FirmwareReplyPayload Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length < 8)
        {
            throw new ProtocolException("升级应答负载长度不足");
        }

        return new FirmwareReplyPayload(BinaryPrimitives.ReadUInt16LittleEndian(s), (FirmwareResult)s[2],
            BinaryPrimitives.ReadUInt32LittleEndian(s[3..]), VersionText.Read(s[7..]));
    }
}

/// <summary>版本号字段：长度 1B + UTF-8。</summary>
internal static class VersionText
{
    private const int MaxLength = 32;

    public static int EncodedLength(string version)
    {
        var length = Encoding.UTF8.GetByteCount(version);
        return length <= MaxLength ? 1 + length : throw new ProtocolException($"版本号超过 {MaxLength} 字节");
    }

    public static void Write(Span<byte> destination, string version) =>
        destination[0] = (byte)Encoding.UTF8.GetBytes(version, destination[1..]);

    public static string Read(ReadOnlySpan<byte> s) => s.Length == 1 + s[0]
        ? Encoding.UTF8.GetString(s[1..])
        : throw new ProtocolException("版本号长度字段不一致");
}
