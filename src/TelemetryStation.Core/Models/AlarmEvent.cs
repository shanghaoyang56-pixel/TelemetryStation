namespace TelemetryStation.Core.Models;

public enum AlarmSource
{
    /// <summary>下位机主动上报（命令字 0x7F）。</summary>
    Device,

    /// <summary>上位机按阈值规则判定。</summary>
    Threshold,

    /// <summary>通信异常，如心跳超时。</summary>
    Communication,
}

/// <summary>
/// 告警事件。阈值告警是边沿触发的：越限时产生一条 Recovered = false，
/// 恢复正常时再产生一条 Recovered = true，中间不重复报。
/// </summary>
public sealed record AlarmEvent(
    DateTimeOffset OccurredAt,
    AlarmSource Source,
    byte Code,
    string Message,
    bool Recovered = false);
