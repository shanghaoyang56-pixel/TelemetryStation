namespace TelemetryStation.Protocol;

/// <summary>
/// 一个通过了 CRC 校验的完整帧。
/// </summary>
public sealed record Frame(byte Version, CommandCode Command, ushort Sequence, byte[] Payload)
{
    public override string ToString() =>
        $"Frame(v{Version}, {Command}, seq={Sequence}, len={Payload.Length})";
}
