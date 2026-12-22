using System.Buffers.Binary;
using TelemetryStation.Core.Models;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Simulator;

/// <summary>
/// 自定义协议的下位机：按周期发遥测和心跳，响应遥控指令和参数设置。
/// 一个实例对应一条连接（串口或一个 TCP 客户端），设备状态由 DeviceModel 维护。
/// </summary>
public sealed class DeviceSimulator(Stream stream, DeviceModel device, SimulatorOptions options, Random random, Action<string> log)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SequenceGenerator _sequence = new();
    private readonly FaultInjector _faults = new(options, random);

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
            var payload = device.GenerateTelemetry();
            var bytes = options.Extended ? AppendExtension(payload) : payload.Encode();
            await SendAsync(CommandCode.Telemetry, bytes, withFaults: true, ct);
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

            await Task.Delay(device.PeriodMs, ct);
        }
    }

    /// <summary>扩展参数：电量 uint8、信号强度 int8、陀螺温度 float32。</summary>
    private static byte[] AppendExtension(TelemetryPayload payload)
    {
        var bytes = new byte[TelemetryPayload.Length + 6];
        payload.Encode().CopyTo(bytes, 0);
        bytes[17] = (byte)Math.Clamp((payload.VoltageMv - 6400) / 20, 0, 100);
        bytes[18] = (byte)(sbyte)(-70 + payload.PitchCentiDeg / 30);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(19), payload.TemperatureDeciC / 10f + 8.25f);
        return bytes;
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
        var buffer = new byte[4096];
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
                try
                {
                    await HandleAsync(frame, ct);
                }
                catch (ProtocolException ex)
                {
                    log($"忽略格式错误的帧：{ex.Message}");
                }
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
                var result = frame.Payload.Length < 1
                    ? AckResult.InvalidArgument
                    : device.Execute(CommandPayload.Decode(frame.Payload).SubCommand);
                await SendAckAsync(frame.Sequence, result, ct);
                break;
            }

            case CommandCode.SetParameter:
            {
                var result = frame.Payload.Length == SetParameterPayload.Length
                    ? device.SetPeriod(SetParameterPayload.Decode(frame.Payload).SamplePeriodMs)
                    : AckResult.InvalidArgument;
                await SendAckAsync(frame.Sequence, result, ct);
                break;
            }

            case CommandCode.FirmwareQuery:
                await SendFirmwareReplyAsync(device.Firmware.Query(frame.Sequence), ct);
                break;

            case CommandCode.FirmwareBegin:
                await SendFirmwareReplyAsync(device.Firmware.Begin(frame.Sequence, FirmwareBeginPayload.Decode(frame.Payload)), ct);
                break;

            case CommandCode.FirmwareData:
                await SendFirmwareReplyAsync(device.Firmware.Write(frame.Sequence, FirmwareDataPayload.Decode(frame.Payload)), ct);
                break;

            case CommandCode.FirmwareEnd:
                await SendFirmwareReplyAsync(device.Firmware.End(frame.Sequence), ct);
                break;

            default:
                await SendAckAsync(frame.Sequence, AckResult.UnknownCommand, ct);
                break;
        }
    }

    private Task SendAckAsync(ushort originalSequence, AckResult result, CancellationToken ct)
        => SendAsync(CommandCode.CommandAck, new AckPayload(originalSequence, result).Encode(), withFaults: false, ct);

    /// <summary>升级应答也参与故障注入，用来验证上位机的重发和去重。</summary>
    private Task SendFirmwareReplyAsync(FirmwareReplyPayload reply, CancellationToken ct)
        => SendAsync(CommandCode.FirmwareReply, reply.Encode(), withFaults: true, ct);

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
}
