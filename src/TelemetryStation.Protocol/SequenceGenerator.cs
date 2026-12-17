namespace TelemetryStation.Protocol;

/// <summary>线程安全的帧序号生成器，0–65535 循环。</summary>
public sealed class SequenceGenerator
{
    private int _value = -1;

    public ushort Next() => (ushort)Interlocked.Increment(ref _value);
}
