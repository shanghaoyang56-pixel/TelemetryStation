using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Recording;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Infrastructure.Transport;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Definitions;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Sources;

public sealed record HeartbeatOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>
/// 自定义二进制协议数据源：字节流传输（串口或 TCP）+ 解帧采集 + 指令下发 + 双向心跳。
/// </summary>
public sealed class FrameTelemetrySource : ITelemetrySource, IRawFrameSource, IParameterSource, IFirmwareTarget
{
    private readonly ITransport _transport;
    private readonly AcquisitionService _acquisition;
    private readonly CommandService _commands;
    private readonly FirmwareUpdateService _firmware;
    private readonly ILogger _logger;
    private readonly ITimer _heartbeatTimer;
    private readonly HeartbeatOptions _heartbeat;
    private readonly LinkMonitor _link;
    private readonly bool _isReplay;
    private volatile RecordingWriter? _recording;

    public FrameTelemetrySource(ITransport transport, ILoggerFactory loggerFactory, TimeProvider? timeProvider = null,
        HeartbeatOptions? heartbeat = null, TelemetryDefinition? definition = null)
    {
        var time = timeProvider ?? TimeProvider.System;
        _heartbeat = heartbeat ?? new HeartbeatOptions();
        _link = new LinkMonitor(time, _heartbeat.Timeout);
        _transport = transport;
        _isReplay = transport is ReplayTransport;
        _logger = loggerFactory.CreateLogger<FrameTelemetrySource>();
        _acquisition = new AcquisitionService(transport, loggerFactory.CreateLogger<AcquisitionService>(), time, definition);
        _commands = new CommandService(transport, _acquisition, loggerFactory.CreateLogger<CommandService>());
        _firmware = new FirmwareUpdateService(_commands, () => _transport.State, loggerFactory.CreateLogger<FirmwareUpdateService>());

        _transport.StateChanged += OnTransportStateChanged;
        _transport.DataReceived += data => _recording?.Write(FrameDirection.Received, data.Span);
        _commands.FrameSent += bytes => _recording?.Write(FrameDirection.Sent, bytes);
        _acquisition.HeartbeatReceived += _link.MarkAlive;
        _acquisition.TelemetryDecoded += p => TelemetryDecoded?.Invoke(p);
        _acquisition.FrameReceived += f => RawFrame?.Invoke("RX", f.Command, FrameBuilder.Build(f));
        _commands.FrameSent += b => RawFrame?.Invoke("TX", (CommandCode)b[3], b);

        _heartbeatTimer = time.CreateTimer(_ => _ = HeartbeatTickAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public string DisplayName => _transport.DisplayName;

    public ConnectionState State => _transport.State;

    public event Action<ConnectionState>? StateChanged;

    public event Action<TelemetryPoint>? TelemetryDecoded;

    public event Action<string, CommandCode, byte[]>? RawFrame;

    public ChannelReader<TelemetryPoint> Telemetry => _acquisition.Telemetry;

    public ChannelReader<AlarmEvent> Alarms => _acquisition.Alarms;

    public TimeSpan? SinceLastAlive => _link.SinceLastAlive;

    public bool IsLinkStale => _link.IsStale;

    public bool IsReplay => _isReplay;

    /// <summary>回放进度 0–1，不是回放时为 null。</summary>
    public double? ReplayProgress => (_transport as ReplayTransport)?.Progress;

    public ParameterSnapshot? LatestParameters => _acquisition.LatestParameters;

    /// <summary>开始把收发的原始字节录到文件。录的是解帧之前的数据，回放时会重新走一遍解析。</summary>
    public void StartRecording(string path)
    {
        StopRecording();
        _recording = new RecordingWriter(path);
    }

    /// <summary>停止录制，返回写入的字节数。</summary>
    public long StopRecording()
    {
        var recording = Interlocked.Exchange(ref _recording, null);
        recording?.Dispose();
        return recording?.BytesWritten ?? 0;
    }

    public CommunicationStats GetStats() => _acquisition.GetStats();

    public void ResetStats() => _acquisition.ResetStats();

    public async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        await _transport.OpenAsync(cancellationToken);
        if (_isReplay)
        {
            return; // 回放没有对端，不发心跳，也不做超时判定
        }

        _link.OnOpened();
        _heartbeatTimer.Change(_heartbeat.Interval, _heartbeat.Interval);
    }

    public async Task CloseAsync()
    {
        _heartbeatTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _link.OnClosed();
        await _transport.CloseAsync();
    }

    public Task<CommandResult> SendRemoteCommandAsync(RemoteCommand command, CancellationToken cancellationToken = default)
        => _commands.SendRemoteCommandAsync(command, cancellationToken);

    public Task<CommandResult> SetSamplePeriodAsync(ushort periodMs, CancellationToken cancellationToken = default)
        => _commands.SetSamplePeriodAsync(periodMs, cancellationToken);

    public Task<string?> QueryFirmwareVersionAsync(CancellationToken cancellationToken = default)
        => _firmware.QueryFirmwareVersionAsync(cancellationToken);

    public Task<string> UpdateFirmwareAsync(FirmwareImage image, IProgress<FirmwareProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => _firmware.UpdateFirmwareAsync(image, progress, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _heartbeatTimer.DisposeAsync();
        _commands.Dispose();
        _acquisition.Dispose();
        await _transport.DisposeAsync();
        StopRecording();
    }

    private void OnTransportStateChanged(ConnectionState state)
    {
        if (state == ConnectionState.Connected)
        {
            _link.OnConnected();
        }
        else
        {
            _link.OnDisconnected();
        }

        StateChanged?.Invoke(state);
    }

    /// <summary>
    /// 每秒向下位机发一次心跳；超过 3 秒没收到下位机心跳，TCP 下主动断开触发重连
    /// （对端掉电、网线拔掉时连接处于半开状态，读不到 0 字节，只能靠心跳发现）。
    /// </summary>
    private async Task HeartbeatTickAsync()
    {
        if (_transport.State != ConnectionState.Connected)
        {
            return;
        }

        try
        {
            await _commands.SendHeartbeatAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
        {
            // 正在断开或重连，下一个周期再发。
        }

        // 每条新连接重新计时，所以重连后对端仍不说话时会继续重试，而不是只断开一次。
        if (_link.IsConnectionDead && _transport is TcpTransport tcp)
        {
            _logger.LogWarning("超过 {Seconds:0.#} 秒没有收到下位机心跳，断开重连", _heartbeat.Timeout.TotalSeconds);
            _link.OnDisconnected();
            tcp.DropConnection();
        }
    }
}
