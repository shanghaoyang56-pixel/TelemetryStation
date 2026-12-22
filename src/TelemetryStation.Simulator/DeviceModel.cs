using TelemetryStation.Core.Models;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Simulator;

/// <summary>
/// 模拟设备本身：开关状态、采样周期、数据生成和指令执行。
/// 与通信方式无关，自定义协议（DeviceSimulator）和 Modbus（ModbusDeviceSimulator）共用。线程安全。
/// </summary>
public sealed class DeviceModel(int defaultPeriodMs, Random random, Action<string> log)
{
    private const double LowVoltageThresholdMv = 7000;

    private readonly object _lock = new();
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private DeviceStatus _switches = DeviceStatus.HeaterOn;
    private readonly int _defaultPeriodMs = defaultPeriodMs;
    private int _periodMs = defaultPeriodMs;

    /// <summary>固件接收区，断线后保留，所以放在设备上而不是连接上。</summary>
    public FirmwareStore Firmware { get; } = new(log);

    public int PeriodMs
    {
        get
        {
            lock (_lock)
            {
                return _periodMs;
            }
        }
    }

    public AckResult Execute(RemoteCommand command)
    {
        lock (_lock)
        {
            switch (command)
            {
                case RemoteCommand.PayloadOn:
                    _switches |= DeviceStatus.PayloadOn;
                    break;
                case RemoteCommand.PayloadOff:
                    _switches &= ~DeviceStatus.PayloadOn;
                    break;
                case RemoteCommand.HeaterOn:
                    _switches |= DeviceStatus.HeaterOn;
                    break;
                case RemoteCommand.HeaterOff:
                    _switches &= ~DeviceStatus.HeaterOn;
                    break;
                case RemoteCommand.Reset:
                    _switches = DeviceStatus.HeaterOn;
                    _periodMs = _defaultPeriodMs;
                    break;
                default:
                    return AckResult.UnknownCommand;
            }
        }

        log($"执行遥控指令 {command}");
        return AckResult.Success;
    }

    public AckResult SetPeriod(ushort periodMs)
    {
        if (!new SetParameterPayload(periodMs).IsValid)
        {
            return AckResult.InvalidArgument;
        }

        lock (_lock)
        {
            _periodMs = periodMs;
        }

        log($"采样周期改为 {periodMs} ms");
        return AckResult.Success;
    }

    /// <summary>用正弦波 + 噪声生成看起来像真实设备的数据。</summary>
    public TelemetryPayload GenerateTelemetry()
    {
        DeviceStatus switches;
        double noise1, noise2, noise3, noise4, noise5;
        lock (_lock)
        {
            switches = _switches;
            noise1 = random.NextDouble();
            noise2 = random.NextDouble();
            noise3 = random.NextDouble();
            noise4 = random.NextDouble();
            noise5 = random.NextDouble();
        }

        static double Noise(double unit, double amplitude) => (unit * 2 - 1) * amplitude;

        var elapsed = DateTime.UtcNow - _startedAt;
        var t = elapsed.TotalSeconds;

        var heaterBoost = switches.HasFlag(DeviceStatus.HeaterOn) ? 5 : 0;
        var temperature = 20 + heaterBoost + 10 * Math.Sin(t / 30) + Noise(noise1, 0.3);

        // 7.4 V 电池，缓慢起伏，偶尔跌破 7.0 V 触发低压告警。
        var payloadLoad = switches.HasFlag(DeviceStatus.PayloadOn) ? 150 : 0;
        var voltage = 7400 + 500 * Math.Sin(t / 20) - payloadLoad + Noise(noise2, 20);
        var current = 1200 + (payloadLoad * 5) + 200 * Math.Sin(t / 7) + Noise(noise3, 30);

        var roll = 5 * Math.Sin(t / 3) + Noise(noise4, 0.1);
        var pitch = 3 * Math.Sin(t / 5 + 1) + Noise(noise5, 0.1);
        var yaw = ((t * 6) % 360) - 180; // 每分钟转一圈，范围 -180° 到 180°

        var status = switches;
        if (voltage < LowVoltageThresholdMv)
        {
            status |= DeviceStatus.LowVoltage;
        }

        if (Math.Abs(roll) > 4.8)
        {
            status |= DeviceStatus.AttitudeAbnormal;
        }

        return new TelemetryPayload(
            TimestampMs: (uint)elapsed.TotalMilliseconds,
            TemperatureDeciC: (short)Math.Round(temperature * 10),
            VoltageMv: (ushort)Math.Round(voltage),
            CurrentMa: (short)Math.Round(current),
            RollCentiDeg: (short)Math.Round(roll * 100),
            PitchCentiDeg: (short)Math.Round(pitch * 100),
            YawCentiDeg: (short)Math.Round(yaw * 100),
            Status: status);
    }
}
