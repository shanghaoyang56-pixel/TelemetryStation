namespace TelemetryStation.Simulator;

/// <summary>
/// 故障注入：丢帧、误码、拆包。用来验证上位机的解析和统计是否可靠。
/// </summary>
public sealed class FaultInjector(SimulatorOptions options, Random random)
{
    public long Dropped { get; private set; }

    public long Corrupted { get; private set; }

    /// <summary>
    /// 返回实际要发送的分段；返回空列表表示整帧被丢弃。
    /// </summary>
    public IReadOnlyList<byte[]> Apply(byte[] frame)
    {
        if (random.NextDouble() < options.DropRate)
        {
            Dropped++;
            return [];
        }

        if (random.NextDouble() < options.CorruptRate)
        {
            frame = (byte[])frame.Clone();
            // 不改帧头，只改后面的字节，保证产生的是 CRC 错误而不是丢失同步。
            var index = random.Next(2, frame.Length);
            frame[index] ^= (byte)random.Next(1, 256);
            Corrupted++;
        }

        if (!options.Split || frame.Length < 4)
        {
            return [frame];
        }

        var chunks = new List<byte[]>();
        var offset = 0;
        while (offset < frame.Length)
        {
            var size = Math.Min(random.Next(1, frame.Length / 2 + 1), frame.Length - offset);
            chunks.Add(frame[offset..(offset + size)]);
            offset += size;
        }

        return chunks;
    }
}
