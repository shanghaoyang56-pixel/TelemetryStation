using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Infrastructure.Transport;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Sources;

/// <summary>
/// 自定义二进制协议数据源：字节流传输（串口或 TCP）+ 解帧采集 + 指令下发 + 双向心跳。
/// </summary>
public sealed class FrameTelemetrySource : ITelemetrySource, IRawFrameSource
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(3);

    private readonly ITransport _transport;
    private readonly AcquisitionService _acquisition;
    private readonly CommandService _commands;
    private readonly ILogger _logger;
    private readonly ITimer _heartbeatTimer;
    private int _timeoutHandled;

    public FrameTelemetrySource(ITransport transport, ILoggerFactory loggerFactory, TimeProvider? timeProvider = null)
    {
        var time = timeProvider ?? TimeProvider.System;
        _transport = transport;
        _logger = loggerFactory.CreateLogger<FrameTelemetrySource>();
        _acquisition = new AcquisitionService(transport, loggerFactory.CreateLogger<AcquisitionService>(), time);
        _commands = new CommandService(transport, _acquisition, loggerFactory.CreateLogger<CommandService>());

        _transport.StateChanged += s => StateChanged?.Invoke(s);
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

    public TimeSpan? SinceLastAlive => _acquisition.SinceLastHeartbeat;

    public CommunicationStats GetStats() => _acquisition.GetStats();

    public void ResetStats() => _acquisition.ResetStats();

    public async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        await _transport.OpenAsync(cancellationToken);
        _heartbeatTimer.Change(HeartbeatInterval, HeartbeatInterval);
    }

    public async Task CloseAsync()
    {
        _heartbeatTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        await _transport.CloseAsync();
    }

    public Task<CommandResult> SendRemoteCommandAsync(RemoteCommand command, CancellationToken cancellationToken = default)
        => _commands.SendRemoteCommandAsync(command, cancellationToken);

    public Task<CommandResult> SetSamplePeriodAsync(ushort periodMs, CancellationToken cancellationToken = default)
        => _commands.SetSamplePeriodAsync(periodMs, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _heartbeatTimer.DisposeAsync();
        _commands.Dispose();
        _acquisition.Dispose();
        await _transport.DisposeAsync();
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

        var since = _acquisition.SinceLastHeartbeat;
        if (since is { } s && s >= HeartbeatTimeout)
        {
            if (Interlocked.Exchange(ref _timeoutHandled, 1) == 0 && _transport is TcpTransport tcp)
            {
                _logger.LogWarning("心跳超时 {Seconds:F1} 秒，主动断开重连", s.TotalSeconds);
                tcp.DropConnection();
            }
        }
        else if (since is not null)
        {
            Interlocked.Exchange(ref _timeoutHandled, 0);
        }
    }
}
