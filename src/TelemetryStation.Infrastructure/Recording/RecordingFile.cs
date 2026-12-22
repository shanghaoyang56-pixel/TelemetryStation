using System.Buffers.Binary;
using System.Threading.Channels;

namespace TelemetryStation.Infrastructure.Recording;

public enum FrameDirection : byte
{
    Received = 0,
    Sent = 1,
}

/// <param name="Elapsed">距录制开始的时间。</param>
public sealed record RecordedChunk(TimeSpan Elapsed, FrameDirection Direction, byte[] Data);

/// <summary>
/// 原始数据录制文件（.tsrec），小端序：
/// 文件头 = "TSREC" + 版本 1B + 保留 2B + 开始时间 int64（Unix 毫秒）；
/// 之后每条 = 相对时间 uint32（ms）+ 方向 1B + 长度 uint16 + 数据。
/// 只追加写，中途断电最多丢最后一条，前面的仍可回放。
/// </summary>
public static class RecordingFile
{
    public const string Extension = ".tsrec";
    internal const int HeaderLength = 16;
    internal const int ChunkHeaderLength = 7;
    internal static readonly byte[] Magic = [(byte)'T', (byte)'S', (byte)'R', (byte)'E', (byte)'C', 1, 0, 0];

    /// <summary>读取文件头，返回录制开始时间。</summary>
    public static DateTimeOffset ReadHeader(Stream stream)
    {
        var header = new byte[HeaderLength];
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length ||
            !header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidDataException("不是有效的录制文件");
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8)));
    }

    /// <summary>读取下一条；到达末尾或最后一条不完整时返回 null。</summary>
    public static async Task<RecordedChunk?> ReadChunkAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[ChunkHeaderLength];
        if (await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken) < header.Length)
        {
            return null;
        }

        var data = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(5))];
        return await stream.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, cancellationToken) == data.Length
            ? new RecordedChunk(TimeSpan.FromMilliseconds(BinaryPrimitives.ReadUInt32LittleEndian(header)), (FrameDirection)header[4], data)
            : null;
    }
}

/// <summary>录制写入器。Write 只入队，不阻塞接收线程；后台任务写文件。</summary>
public sealed class RecordingWriter : IDisposable
{
    private readonly FileStream _file;
    private readonly TimeProvider _time;
    private readonly long _startedAt;
    private readonly Channel<byte[]> _queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _loop;
    private long _bytesWritten;

    public RecordingWriter(string path, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        _startedAt = _time.GetTimestamp();

        var header = new byte[RecordingFile.HeaderLength];
        RecordingFile.Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), _time.GetUtcNow().ToUnixTimeMilliseconds());
        _file.Write(header);
        _loop = Task.Run(WriteLoopAsync);
    }

    public long BytesWritten => Interlocked.Read(ref _bytesWritten);

    public void Write(FrameDirection direction, ReadOnlySpan<byte> data)
    {
        var elapsed = (uint)_time.GetElapsedTime(_startedAt).TotalMilliseconds;
        while (data.Length > 0)
        {
            var part = data[..Math.Min(data.Length, ushort.MaxValue)];
            var chunk = new byte[RecordingFile.ChunkHeaderLength + part.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(chunk, elapsed);
            chunk[4] = (byte)direction;
            BinaryPrimitives.WriteUInt16LittleEndian(chunk.AsSpan(5), (ushort)part.Length);
            part.CopyTo(chunk.AsSpan(RecordingFile.ChunkHeaderLength));
            _queue.Writer.TryWrite(chunk);
            data = data[part.Length..];
        }
    }

    /// <summary>写完队列里剩余的数据再关闭文件。</summary>
    public void Dispose()
    {
        _queue.Writer.TryComplete();
        try
        {
            _loop.GetAwaiter().GetResult();
        }
        catch (IOException)
        {
            // 磁盘满等：已写入的部分仍可回放
        }

        _file.Dispose();
    }

    private async Task WriteLoopAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_queue.Reader.TryRead(out var chunk))
            {
                await _file.WriteAsync(chunk).ConfigureAwait(false);
                Interlocked.Add(ref _bytesWritten, chunk.Length);
            }

            await _file.FlushAsync().ConfigureAwait(false);
        }
    }
}
