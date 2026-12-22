namespace TelemetryStation.Protocol;

/// <summary>
/// 命令字，见 docs/protocol.md。
/// </summary>
public enum CommandCode : byte
{
    /// <summary>遥测数据，下位机 → 上位机。</summary>
    Telemetry = 0x01,

    /// <summary>心跳，双向，无负载。</summary>
    Heartbeat = 0x02,

    /// <summary>遥控指令，上位机 → 下位机。</summary>
    Command = 0x10,

    /// <summary>指令应答，下位机 → 上位机。</summary>
    CommandAck = 0x11,

    /// <summary>参数设置，上位机 → 下位机。</summary>
    SetParameter = 0x20,

    /// <summary>固件升级开始，上位机 → 下位机。</summary>
    FirmwareBegin = 0x30,

    /// <summary>固件数据块，上位机 → 下位机。</summary>
    FirmwareData = 0x31,

    /// <summary>固件发送完毕、请求整包校验，上位机 → 下位机。</summary>
    FirmwareEnd = 0x32,

    /// <summary>查询固件版本，上位机 → 下位机。</summary>
    FirmwareQuery = 0x33,

    /// <summary>固件升级应答，下位机 → 上位机。</summary>
    FirmwareReply = 0x3F,

    /// <summary>设备告警，下位机 → 上位机。</summary>
    DeviceAlarm = 0x7F,
}
