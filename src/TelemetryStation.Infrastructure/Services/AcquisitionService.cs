using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Definitions;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Services;

/// <summary>
/// 采集服务：接收线程上把字节流切成帧、解码，然后写入 Channel 队列。
/// 界面和存储各自从队列消费，接收线程从不直接碰界面。
/// </summary>
public sealed class AcquisitionService : IDisposable
{
    private readonly ITransport _transport;
    private readonly ILogger<AcquisitionService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TelemetryDefinition _definition;
    private readonly FrameParser _parser;
    private volatile ParameterSnapshot? _latest;
    private readonly SequenceTracker _frameSequence = new();
    private readonly object _parseLock = new();
    private readonly ITimer _pollTimer;

    private readonly Channel<TelemetryPoint> _telemetry = Channel.CreateBounded<TelemetryPoint>(
        new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest });

    private readonly Channel<AlarmEvent> _alarms = Channel.CreateUnbounded<AlarmEvent>();

    public AcquisitionService(ITransport transport, ILogger<AcquisitionService> logger, TimeProvider? timeProvider = null,
        TelemetryDefinition? definition = null)
    {
        _definition = definition ?? TelemetryDefinition.Default;
        _transport = transport;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _parser = new FrameParser(TimeSpan.FromMilliseconds(500), _timeProvider);
        _transport.DataReceived += OnDataReceived;
        _transport.StateChanged += OnTransportStateChanged;

        // 空闲时也定期检查半包超时。
        _pollTimer = _timeProvider.CreateTimer(_ => Poll(), null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
    }

    /// <summary>遥测数据队列（换算后）。</summary>
    public ChannelReader<TelemetryPoint> Telemetry => _telemetry.Reader;

    /// <summary>最近一帧遥测的全部参数。</summary>
    public ParameterSnapshot? LatestParameters => _latest;

    /// <summary>设备告警队列。</summary>
    public ChannelReader<AlarmEvent> Alarms => _alarms.Reader;

    /// <summary>收到指令应答时触发（在接收线程上）。</summary>
    public event Action<AckPayload>? AckReceived;

    /// <summary>收到固件升级应答时触发（在接收线程上）。</summary>
    public event Action<FirmwareReplyPayload>? FirmwareReplyReceived;

    /// <summary>每收到一个通过校验的帧时触发（在接收线程上），用于原始帧 Hex 显示。</summary>
    public event Action<Frame>? FrameReceived;

    /// <summary>
    /// 每解码出一个遥测点时触发（在接收线程上），用于写库和阈值告警。
    /// 订阅方只能做入队这类轻量操作，不能阻塞接收线程。
    /// </summary>
    public event Action<TelemetryPoint>? TelemetryDecoded;

    /// <summary>收到下位机心跳时触发（在接收线程上）。</summary>
    public event Action? HeartbeatReceived;

    public CommunicationStats GetStats()
    {
        lock (_parseLock)
        {
            return new CommunicationStats(
                _frameSequence.Received, _frameSequence.Lost, _parser.CrcErrors, _parser.DiscardedBytes);
        }
    }

    public void ResetStats()
    {
        lock (_parseLock)
        {
            _frameSequence.Reset();
            _parser.ResetStats();
        }
    }

    public void Dispose()
    {
        _transport.DataReceived -= OnDataReceived;
        _transport.StateChanged -= OnTransportStateChanged;
        _pollTimer.Dispose();
        _telemetry.Writer.TryComplete();
        _alarms.Writer.TryComplete();
    }

    /// <summary>新连接是一条新的字节流，上一条连接残留的半帧不能和它拼在一起。</summary>
    private void OnTransportStateChanged(ConnectionState state)
    {
        if (state == ConnectionState.Connected)
        {
            lock (_parseLock)
            {
                _parser.Reset();
            }
        }
    }

    private void OnDataReceived(ReadOnlyMemory<byte> data)
    {
        IReadOnlyList<Frame> frames;
        lock (_parseLock)
        {
            frames = _parser.Append(data.Span);
        }

        Dispatch(frames);
    }

    private void Poll()
    {
        IReadOnlyList<Frame> frames;
        lock (_parseLock)
        {
            frames = _parser.Poll();
        }

        Dispatch(frames);
    }

    private void Dispatch(IReadOnlyList<Frame> frames)
    {
        foreach (var frame in frames)
        {
            FrameReceived?.Invoke(frame);
            try
            {
                Handle(frame);
            }
            catch (ProtocolException ex)
            {
                _logger.LogWarning("负载格式错误：{Frame}，{Message}", frame, ex.Message);
            }
        }
    }

    private void Handle(Frame frame)
    {
        var now = _timeProvider.GetUtcNow();

        // 下位机所有帧共用一个序号计数器，所以按全部帧统计丢包。
        lock (_parseLock)
        {
            _frameSequence.Observe(frame.Sequence);
        }

        switch (frame.Command)
        {
            case CommandCode.Telemetry:
            {
                var snapshot = _definition.Decode(frame.Payload);
                _latest = snapshot;
                var point = _definition.ToPoint(snapshot, frame.Sequence, now);
                _telemetry.Writer.TryWrite(point);
                TelemetryDecoded?.Invoke(point);
                break;
            }

            case CommandCode.Heartbeat:
                HeartbeatReceived?.Invoke();
                break;

            case CommandCode.CommandAck:
                AckReceived?.Invoke(AckPayload.Decode(frame.Payload));
                break;

            case CommandCode.FirmwareReply:
                FirmwareReplyReceived?.Invoke(FirmwareReplyPayload.Decode(frame.Payload));
                break;

            case CommandCode.DeviceAlarm:
            {
                var alarm = DeviceAlarmPayload.Decode(frame.Payload);
                _alarms.Writer.TryWrite(new AlarmEvent(now, AlarmSource.Device, alarm.Code, alarm.Description));
                break;
            }

            default:
                _logger.LogDebug("忽略命令字 {Command}", frame.Command);
                break;
        }
    }
}
