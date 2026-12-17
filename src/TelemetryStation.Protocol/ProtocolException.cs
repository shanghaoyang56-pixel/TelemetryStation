namespace TelemetryStation.Protocol;

/// <summary>帧已通过 CRC，但负载内容不符合协议。</summary>
public sealed class ProtocolException(string message) : Exception(message);
