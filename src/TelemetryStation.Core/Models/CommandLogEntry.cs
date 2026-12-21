namespace TelemetryStation.Core.Models;

/// <summary>
/// 一条指令下发记录。
/// </summary>
/// <param name="SentAt">首次发送时间。</param>
/// <param name="Command">指令描述，如 "遥控 PayloadOn"、"采样周期 50 ms"。</param>
/// <param name="Sequence">帧序号。</param>
/// <param name="Result">应答结果，超时为 "Timeout"。</param>
/// <param name="Attempts">实际发送次数（含重发）。</param>
public sealed record CommandLogEntry(
    DateTimeOffset SentAt,
    string Command,
    ushort Sequence,
    string Result,
    int Attempts);
