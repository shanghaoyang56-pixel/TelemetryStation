namespace TelemetryStation.Core.Models;

/// <summary>
/// 一条已换算成工程单位的遥测数据。
/// </summary>
/// <param name="DeviceTimestampMs">设备上电后的毫秒数。</param>
/// <param name="ReceivedAt">上位机收到这条数据的时间。</param>
/// <param name="Sequence">帧序号。</param>
/// <param name="TemperatureC">温度，°C。</param>
/// <param name="VoltageMv">母线电压，mV。</param>
/// <param name="CurrentMa">电流，mA。</param>
/// <param name="RollDeg">滚转角，°。</param>
/// <param name="PitchDeg">俯仰角，°。</param>
/// <param name="YawDeg">偏航角，°。</param>
/// <param name="Status">状态位。</param>
public sealed record TelemetryPoint(
    uint DeviceTimestampMs,
    DateTimeOffset ReceivedAt,
    ushort Sequence,
    double TemperatureC,
    int VoltageMv,
    int CurrentMa,
    double RollDeg,
    double PitchDeg,
    double YawDeg,
    DeviceStatus Status);
