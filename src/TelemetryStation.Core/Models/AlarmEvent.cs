namespace TelemetryStation.Core.Models;

public enum AlarmSource
{
    /// <summary>下位机主动上报（命令字 0x7F）。</summary>
    Device,

    /// <summary>上位机按阈值规则判定。</summary>
    Threshold,

    /// <summary>通信异常，如断线、CRC 错误过多。</summary>
    Communication,
}

public sealed record AlarmEvent(
    DateTimeOffset OccurredAt,
    AlarmSource Source,
    byte Code,
    string Message);
