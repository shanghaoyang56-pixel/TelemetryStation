namespace TelemetryStation.Protocol.Tests;

public class FrameParserTests
{
    private static byte[] Telemetry(ushort seq, int payloadLength = 17)
    {
        var payload = Enumerable.Range(0, payloadLength).Select(i => (byte)(i + seq)).ToArray();
        return FrameBuilder.Build(CommandCode.Telemetry, seq, payload);
    }

    [Fact]
    public void SingleFrame()
    {
        var parser = new FrameParser();
        var frames = parser.Append(Telemetry(7));

        var frame = Assert.Single(frames);
        Assert.Equal(CommandCode.Telemetry, frame.Command);
        Assert.Equal(7, frame.Sequence);
        Assert.Equal(17, frame.Payload.Length);
        Assert.Equal(0, parser.BufferedBytes);
    }

    [Fact]
    public void StickyPackets_MultipleFramesInOneRead()
    {
        var parser = new FrameParser();
        var data = Telemetry(1).Concat(Telemetry(2)).Concat(FrameBuilder.Build(CommandCode.Heartbeat, 3, [])).ToArray();

        var frames = parser.Append(data);

        Assert.Equal([1, 2, 3], frames.Select(f => (int)f.Sequence));
        Assert.Equal(CommandCode.Heartbeat, frames[2].Command);
    }

    [Fact]
    public void HalfPacket_FrameSplitAcrossReads()
    {
        var parser = new FrameParser();
        var data = Telemetry(9);

        Assert.Empty(parser.Append(data.AsSpan(0, 3)));   // 帧头 + 版本
        Assert.Empty(parser.Append(data.AsSpan(3, 10)));  // 头部剩余 + 部分负载
        var frames = parser.Append(data.AsSpan(13));      // 剩下的

        Assert.Equal(9, Assert.Single(frames).Sequence);
    }

    [Fact]
    public void HeaderSplitBetweenReads()
    {
        var parser = new FrameParser();
        var data = Telemetry(5);

        Assert.Empty(parser.Append(data.AsSpan(0, 1)));   // 只有 0xEB
        Assert.Equal(1, parser.BufferedBytes);            // 半个帧头被保留
        Assert.Single(parser.Append(data.AsSpan(1)));
    }

    [Fact]
    public void ByteByByte()
    {
        var parser = new FrameParser();
        var data = Telemetry(1).Concat(Telemetry(2)).ToArray();

        var frames = new List<Frame>();
        foreach (var b in data)
        {
            frames.AddRange(parser.Append([b]));
        }

        Assert.Equal(2, frames.Count);
    }

    [Fact]
    public void GarbageBeforeHeaderIsDiscarded()
    {
        var parser = new FrameParser();
        byte[] garbage = [0x00, 0x11, 0xEB, 0x22, 0x90];
        var frames = parser.Append(garbage.Concat(Telemetry(4)).ToArray());

        Assert.Equal(4, Assert.Single(frames).Sequence);
        Assert.Equal(garbage.Length, parser.DiscardedBytes);
    }

    [Fact]
    public void CrcErrorIsCountedAndNextFrameStillParsed()
    {
        var parser = new FrameParser();
        var bad = Telemetry(1);
        bad[10] ^= 0xFF; // 改坏负载里的一个字节

        var frames = parser.Append(bad.Concat(Telemetry(2)).ToArray());

        Assert.Equal(2, Assert.Single(frames).Sequence);
        Assert.Equal(1, parser.CrcErrors);
    }

    [Fact]
    public void FakeHeaderWithHugeLengthIsSkipped()
    {
        var parser = new FrameParser();
        // EB 90 后面跟一个超过上限的长度字段 (0xFFFF)
        byte[] fake = [0xEB, 0x90, 0x01, 0x01, 0x00, 0x00, 0xFF, 0xFF];

        var frames = parser.Append(fake.Concat(Telemetry(3)).ToArray());

        Assert.Equal(3, Assert.Single(frames).Sequence);
    }

    [Fact]
    public void PayloadContainingHeaderBytesIsNotSplit()
    {
        var parser = new FrameParser();
        byte[] payload = [0xEB, 0x90, 0xEB, 0x90, 0x00];
        var frame = FrameBuilder.Build(CommandCode.Telemetry, 1, payload);

        var parsed = Assert.Single(parser.Append(frame));
        Assert.Equal(payload, parsed.Payload);
    }

    [Fact]
    public void PartialFrameTimesOutAndParserResyncs()
    {
        var clock = new ManualTimeProvider();
        var parser = new FrameParser(TimeSpan.FromMilliseconds(500), clock);

        // 一帧只来了一半，后面再也没来。
        var truncated = Telemetry(1).AsSpan(0, 12).ToArray();
        Assert.Empty(parser.Append(truncated));

        clock.Advance(TimeSpan.FromMilliseconds(600));
        Assert.Empty(parser.Poll());

        // 超时后半包被丢弃，新帧能正常解析。
        Assert.Equal(0, parser.BufferedBytes);
        Assert.Equal(2, Assert.Single(parser.Append(Telemetry(2))).Sequence);
    }

    [Fact]
    public void PartialFrameWithinTimeoutIsKept()
    {
        var clock = new ManualTimeProvider();
        var parser = new FrameParser(TimeSpan.FromMilliseconds(500), clock);
        var data = Telemetry(1);

        parser.Append(data.AsSpan(0, 12));
        clock.Advance(TimeSpan.FromMilliseconds(300));
        var frames = parser.Append(data.AsSpan(12));

        Assert.Single(frames);
    }

    [Fact]
    public void RandomFuzz_AllValidFramesRecovered()
    {
        var random = new Random(42);
        var parser = new FrameParser();
        var stream = new List<byte>();
        const int frameCount = 500;

        for (ushort i = 0; i < frameCount; i++)
        {
            // 帧间随机插入不含 0xEB 的垃圾字节
            var junk = random.Next(0, 5);
            for (var j = 0; j < junk; j++)
            {
                stream.Add((byte)random.Next(0, 0xEB));
            }

            stream.AddRange(Telemetry(i, random.Next(0, 64)));
        }

        var frames = new List<Frame>();
        var offset = 0;
        while (offset < stream.Count)
        {
            var chunk = Math.Min(random.Next(1, 40), stream.Count - offset);
            frames.AddRange(parser.Append(stream.GetRange(offset, chunk).ToArray()));
            offset += chunk;
        }

        Assert.Equal(frameCount, frames.Count);
        Assert.Equal(Enumerable.Range(0, frameCount), frames.Select(f => (int)f.Sequence));
        Assert.Equal(0, parser.CrcErrors);
    }
}
