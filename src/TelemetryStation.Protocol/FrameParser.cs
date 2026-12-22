using System.Buffers.Binary;

namespace TelemetryStation.Protocol;

/// <summary>
/// 流式解帧器：处理粘包、半包、帧头前的垃圾字节、CRC 错误和假帧头。
/// 非线程安全，每条连接用一个实例，在同一个接收线程里调用。
/// </summary>
/// <remarks>
/// 算法（与 docs/protocol.md 一致）：
/// 1. 找 EB 90；找不到就只保留可能是半个帧头的最后 1 字节。
/// 2. 丢掉帧头前的字节。
/// 3. 不足 8 字节则等待。
/// 4. 长度超过上限视为假帧头，丢 1 字节重新同步。
/// 5. 不足整帧则等待；等待超过超时时间则丢 1 字节重新同步。
/// 6. CRC 不对则丢 1 字节重新同步。
/// 7. 通过则输出整帧，继续处理剩余字节。
/// </remarks>
public sealed class FrameParser
{
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _partialFrameTimeout;

    private byte[] _buffer;
    private int _count;
    private long? _partialSince;

    public FrameParser(TimeSpan? partialFrameTimeout = null, TimeProvider? timeProvider = null)
    {
        _partialFrameTimeout = partialFrameTimeout ?? TimeSpan.FromMilliseconds(500);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _buffer = new byte[ProtocolConstants.MaxFrameLength * 2];
    }

    /// <summary>成功解析的帧数。</summary>
    public long FramesParsed { get; private set; }

    /// <summary>CRC 校验失败次数。</summary>
    public long CrcErrors { get; private set; }

    /// <summary>因重新同步而丢弃的字节数（垃圾字节、假帧头、超时半包）。</summary>
    public long DiscardedBytes { get; private set; }

    /// <summary>缓冲区里还没处理完的字节数。</summary>
    public int BufferedBytes => _count;

    /// <summary>
    /// 追加收到的字节，返回本次能切出的所有完整帧（可能 0 个、1 个或多个）。
    /// </summary>
    public IReadOnlyList<Frame> Append(ReadOnlySpan<byte> data)
    {
        EnsureCapacity(_count + data.Length);
        data.CopyTo(_buffer.AsSpan(_count));
        _count += data.Length;
        return Parse();
    }

    /// <summary>
    /// 不追加数据，只检查半包是否超时。接收线程空闲时可定期调用。
    /// </summary>
    public IReadOnlyList<Frame> Poll() => Parse();

    /// <summary>清空缓冲区，换到新的字节流时调用。统计不受影响。</summary>
    public void Reset()
    {
        _count = 0;
        _partialSince = null;
    }

    public void ResetStats()
    {
        FramesParsed = 0;
        CrcErrors = 0;
        DiscardedBytes = 0;
    }

    private List<Frame> Parse()
    {
        var frames = new List<Frame>();

        while (_count > 0)
        {
            var headerIndex = FindHeader();
            if (headerIndex < 0)
            {
                // 最后 1 字节如果是 0xEB，可能是被拆开的帧头，先留着。
                var keep = _buffer[_count - 1] == ProtocolConstants.Header0 ? 1 : 0;
                Discard(_count - keep);
                break;
            }

            if (headerIndex > 0)
            {
                Discard(headerIndex);
            }

            if (_count < ProtocolConstants.HeaderLength)
            {
                if (WaitOrTimeout())
                {
                    continue;
                }

                break;
            }

            var payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(6, 2));
            if (payloadLength > ProtocolConstants.MaxPayloadLength)
            {
                Discard(1);
                continue;
            }

            var frameLength = ProtocolConstants.Overhead + payloadLength;
            if (_count < frameLength)
            {
                if (WaitOrTimeout())
                {
                    continue;
                }

                break;
            }

            var span = _buffer.AsSpan(0, frameLength);
            var crcEnd = ProtocolConstants.HeaderLength + payloadLength;
            var expected = BinaryPrimitives.ReadUInt16LittleEndian(span[crcEnd..]);
            var actual = Crc16Modbus.Compute(span[2..crcEnd]);
            if (expected != actual)
            {
                CrcErrors++;
                Discard(1);
                continue;
            }

            frames.Add(new Frame(
                Version: span[2],
                Command: (CommandCode)span[3],
                Sequence: BinaryPrimitives.ReadUInt16LittleEndian(span[4..]),
                Payload: span[ProtocolConstants.HeaderLength..crcEnd].ToArray()));
            FramesParsed++;
            Consume(frameLength);
        }

        if (_count == 0)
        {
            _partialSince = null;
        }

        return frames;
    }

    /// <summary>
    /// 半包等待。返回 true 表示已超时并丢了 1 字节，调用方应继续循环重新同步。
    /// </summary>
    private bool WaitOrTimeout()
    {
        var now = _timeProvider.GetTimestamp();
        if (_partialSince is null)
        {
            _partialSince = now;
            return false;
        }

        if (_timeProvider.GetElapsedTime(_partialSince.Value, now) < _partialFrameTimeout)
        {
            return false;
        }

        Discard(1);
        return true;
    }

    private int FindHeader()
    {
        var span = _buffer.AsSpan(0, _count);
        for (var i = 0; i < span.Length - 1; i++)
        {
            if (span[i] == ProtocolConstants.Header0 && span[i + 1] == ProtocolConstants.Header1)
            {
                return i;
            }
        }

        return -1;
    }

    private void Discard(int length)
    {
        DiscardedBytes += length;
        Consume(length);
    }

    private void Consume(int length)
    {
        _count -= length;
        if (_count > 0)
        {
            Buffer.BlockCopy(_buffer, length, _buffer, 0, _count);
        }

        // 缓冲区开头变了，半包计时重新开始。
        _partialSince = null;
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _buffer.Length)
        {
            return;
        }

        var newSize = Math.Max(required, _buffer.Length * 2);
        Array.Resize(ref _buffer, newSize);
    }
}
