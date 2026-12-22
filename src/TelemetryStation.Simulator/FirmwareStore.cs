using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Simulator;

/// <summary>
/// 下位机侧的固件接收区。只接受按顺序写入的数据块；断线后保留已收到的部分，
/// 上位机用相同的大小和 CRC 重新开始时从断点继续。
/// </summary>
public sealed class FirmwareStore(Action<string> log)
{
    public const int Capacity = 4 * 1024 * 1024;

    private readonly object _lock = new();
    private FirmwareBeginPayload? _pending;
    private byte[] _buffer = [];
    private int _received;

    public string RunningVersion { get; private set; } = "1.0.0";

    /// <summary>升级成功后运行的固件内容，测试用来核对。</summary>
    public byte[]? RunningImage { get; private set; }

    public FirmwareReplyPayload Query(ushort sequence)
    {
        lock (_lock)
        {
            return Reply(sequence, FirmwareResult.Ok);
        }
    }

    public FirmwareReplyPayload Begin(ushort sequence, FirmwareBeginPayload begin)
    {
        lock (_lock)
        {
            if (begin.Size is 0 or > Capacity)
            {
                return Reply(sequence, FirmwareResult.InvalidArgument);
            }

            if (_pending == begin)
            {
                log($"固件 {begin.Version} 从 {_received} / {begin.Size} 字节处续传");
            }
            else
            {
                (_pending, _buffer, _received) = (begin, new byte[begin.Size], 0);
                log($"开始接收固件 {begin.Version}，共 {begin.Size} 字节");
            }

            return Reply(sequence, FirmwareResult.Ok);
        }
    }

    public FirmwareReplyPayload Write(ushort sequence, FirmwareDataPayload block)
    {
        lock (_lock)
        {
            if (_pending is null)
            {
                return Reply(sequence, FirmwareResult.NotStarted);
            }

            // 应答丢失时上位机会重发同一块：已经写过就直接应答成功，不重复写。
            if (block.Offset + block.Data.Length == _received)
            {
                return Reply(sequence, FirmwareResult.Ok);
            }

            if (block.Offset != _received || block.Offset + block.Data.Length > _buffer.Length)
            {
                return Reply(sequence, FirmwareResult.OffsetMismatch);
            }

            block.Data.CopyTo(_buffer, _received);
            _received += block.Data.Length;
            return Reply(sequence, FirmwareResult.Ok);
        }
    }

    public FirmwareReplyPayload End(ushort sequence)
    {
        lock (_lock)
        {
            if (_pending is null)
            {
                return Reply(sequence, FirmwareResult.NotStarted);
            }

            if (_received != _buffer.Length)
            {
                return Reply(sequence, FirmwareResult.OffsetMismatch);
            }

            if (Crc32.Compute(_buffer) != _pending.Crc32)
            {
                log("固件校验失败，丢弃已接收的数据");
                (_pending, _received) = (null, 0);
                return Reply(sequence, FirmwareResult.ChecksumError);
            }

            (RunningVersion, RunningImage) = (_pending.Version, _buffer);
            (_pending, _received) = (null, 0);
            log($"固件校验通过，当前版本 {RunningVersion}");
            return Reply(sequence, FirmwareResult.Ok);
        }
    }

    private FirmwareReplyPayload Reply(ushort sequence, FirmwareResult result) =>
        new(sequence, result, (uint)_received, RunningVersion);
}
