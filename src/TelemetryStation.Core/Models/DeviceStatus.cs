namespace TelemetryStation.Core.Models;

/// <summary>
/// 遥测负载里的状态位（1 字节）。
/// </summary>
[Flags]
public enum DeviceStatus : byte
{
    None = 0,
    PayloadOn = 1 << 0,
    HeaterOn = 1 << 1,
    LowVoltage = 1 << 2,
    AttitudeAbnormal = 1 << 3,
}
