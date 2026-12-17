namespace TelemetryStation.Protocol;

public static class ProtocolConstants
{
    public const byte Header0 = 0xEB;
    public const byte Header1 = 0x90;

    public const byte CurrentVersion = 0x01;

    /// <summary>帧头 2 + 版本 1 + 命令字 1 + 序号 2 + 长度 2。</summary>
    public const int HeaderLength = 8;

    public const int CrcLength = 2;

    /// <summary>帧头和 CRC 之外的固定开销：一帧总长 = Overhead + 负载长度。</summary>
    public const int Overhead = HeaderLength + CrcLength;

    public const int MaxPayloadLength = 1024;

    public const int MaxFrameLength = Overhead + MaxPayloadLength;
}
