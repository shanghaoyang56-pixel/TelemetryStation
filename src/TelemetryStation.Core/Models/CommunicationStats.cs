namespace TelemetryStation.Core.Models;

/// <summary>
/// 通信统计快照，界面上显示收包率、丢包数、CRC 错误数。
/// </summary>
public sealed record CommunicationStats(
    long FramesReceived,
    long FramesLost,
    long CrcErrors,
    long DiscardedBytes)
{
    public static CommunicationStats Empty { get; } = new(0, 0, 0, 0);

    /// <summary>收包率 = 收到 / (收到 + 丢失)，没有数据时为 1。</summary>
    public double ReceiveRate =>
        FramesReceived + FramesLost == 0 ? 1.0 : (double)FramesReceived / (FramesReceived + FramesLost);
}
