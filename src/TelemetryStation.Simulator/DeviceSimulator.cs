using TelemetryStation.Core.Models;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Simulator;

/// <summary>
/// 模拟一台下位机：按周期发遥测和心跳，响应遥控指令和参数设置。
/// 一个实例对应一条连接（串口或一个 TCP 客户端）。
/// </summary>
public sealed class DeviceSimulator(Stream stream, SimulatorOptions options, Random random, Action<string> log)
{
    private const double LowVoltageThresholdMv = 7000;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SequenceGenerator _sequence = new();
    private readonly FaultInjector _faults = new(options, random);
    private readonly DateTime _startedAt = DateTime.UtcNow;

    private volatile int _periodMs = options.PeriodMs;
    private DeviceStatus _switches = DeviceStatus.HeaterOn;
    private bool _lowVoltageReported;

    public long TelemetrySent { get; private set; }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new[]
        {
            TelemetryLoopAsync(cts.Token),
            HeartbeatLoopAsync(cts.Token),
            ReceiveLoopAsync(cts.Token),
        };

        // 任意一个循环结束（比如连接断开）就停掉其他循环。
        var first = await Task.WhenAny(tasks);
        await cts.CancelAsync();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
        }

        await first; // 把真正的异常抛出去
    }

    private async Task TelemetryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var payload = GenerateTelemetry();
            await SendAsync(CommandCode.Telemetry, payload.Encode(), withFaults: true, ct);
            TelemetrySent++;

            if (payload.Status.HasFlag(DeviceStatus.LowVoltage) && !_lowVoltageReported)
            {
                _lowVoltageReported = true;
                var alarm = new DeviceAlarmPayload(0x01, $"母线电压过低：{payload.VoltageMv} mV");
                await SendAsync(CommandCode.DeviceAlarm, alarm.Encode(), withFaults: false, ct);
                log($"上报告警：{alarm.Description}");
            }
            else if (!payload.Status.HasFlag(DeviceStatus.LowVoltage))
            {
                _lowVoltageReported = false;
            }

            if (TelemetrySent % 100 == 0)
            {
                log($"已发遥测 {TelemetrySent} 帧，注入丢帧 {_faults.Dropped}，误码 {_faults.Corrupted}");
            }

            await Task.Delay(_periodMs, ct);
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await SendAsync(CommandCode.Heartbeat, [], withFaults: false, ct);
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var parser = new FrameParser();
        var buffer = new byte[1024];
        while (!ct.IsCancellationRequested)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                log("连接已关闭");
                return;
            }

            foreach (var frame in parser.Append(buffer.AsSpan(0, read)))
            {
                await HandleAsync(frame, ct);
            }
        }
    }

    private async Task HandleAsync(Frame frame, CancellationToken ct)
    {
        switch (frame.Command)
        {
            case CommandCode.Heartbeat:
                break;

            case CommandCode.Command:
            {
                var result = ExecuteCommand(frame.Payload);
                await SendAckAsync(frame.Sequence, result, ct);
                break;
            }

            case CommandCode.SetParameter:
            {
                var result = AckResult.InvalidArgument;
                if (frame.Payload.Length == SetParameterPayload.Length)
                {
                    var p = SetParameterPayload.Decode(frame.Payload);
                    if (p.IsValid)
                    {
                        _periodMs = p.SamplePeriodMs;
                        result = AckResult.Success;
                        log($"采样周期改为 {p.SamplePeriodMs} ms");
                    }
                }

                await SendAckAsync(frame.Sequence, result, ct);
                break;
            }

            default:
                await SendAckAsync(frame.Sequence, AckResult.UnknownCommand, ct);
                break;
        }
    }

    private AckResult ExecuteCommand(byte[] payload)
    {
        if (payload.Length < 1)
        {
            return AckResult.InvalidArgument;
        }

        var command = CommandPayload.Decode(payload);
        switch (command.SubCommand)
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
                _periodMs = options.PeriodMs;
                break;
            default:
                return AckResult.UnknownCommand;
        }

        log($"执行遥控指令 {command.SubCommand}");
        return AckResult.Success;
    }

    private Task SendAckAsync(ushort originalSequence, AckResult result, CancellationToken ct)
        => SendAsync(CommandCode.CommandAck, new AckPayload(originalSequence, result).Encode(), withFaults: false, ct);

    private async Task SendAsync(CommandCode command, byte[] payload, bool withFaults, CancellationToken ct)
    {
        var frame = FrameBuilder.Build(command, _sequence.Next(), payload);
        IReadOnlyList<byte[]> chunks = withFaults ? _faults.Apply(frame) : [frame];

        await _writeLock.WaitAsync(ct);
        try
        {
            for (var i = 0; i < chunks.Count; i++)
            {
                await stream.WriteAsync(chunks[i], ct);
                if (i < chunks.Count - 1)
                {
                    await stream.FlushAsync(ct);
                    await Task.Delay(random.Next(0, 5), ct);
                }
            }

            await stream.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>用正弦波 + 噪声生成看起来像真实设备的数据。</summary>
    private TelemetryPayload GenerateTelemetry()
    {
        var elapsed = DateTime.UtcNow - _startedAt;
        var t = elapsed.TotalSeconds;
        double Noise(double amplitude) => (random.NextDouble() * 2 - 1) * amplitude;

        var heaterBoost = _switches.HasFlag(DeviceStatus.HeaterOn) ? 5 : 0;
        var temperature = 20 + heaterBoost + 10 * Math.Sin(t / 30) + Noise(0.3);

        // 7.4 V 电池，缓慢起伏，偶尔跌破 7.0 V 触发低压告警。
        var payloadLoad = _switches.HasFlag(DeviceStatus.PayloadOn) ? 150 : 0;
        var voltage = 7400 + 500 * Math.Sin(t / 20) - payloadLoad + Noise(20);
        var current = 1200 + (payloadLoad * 5) + 200 * Math.Sin(t / 7) + Noise(30);

        var roll = 5 * Math.Sin(t / 3) + Noise(0.1);
        var pitch = 3 * Math.Sin(t / 5 + 1) + Noise(0.1);
        var yaw = ((t * 6) % 360) - 180; // 每分钟转一圈，范围 -180° 到 180°

        var status = _switches;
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
