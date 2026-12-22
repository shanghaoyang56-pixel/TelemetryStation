using System.Threading.Channels;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Definitions;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Sources;

/// <summary>
/// 遥测数据源：界面只和这个接口打交道，不关心底下是自定义协议（串口 / TCP）还是 Modbus TCP 轮询。
/// 切换传输方式 = 换一个实现。
/// </summary>
public interface ITelemetrySource : IAsyncDisposable
{
    string DisplayName { get; }

    ConnectionState State { get; }

    event Action<ConnectionState>? StateChanged;

    /// <summary>每解码出一个遥测点时触发（后台线程上），只能做入队这类轻量操作。</summary>
    event Action<TelemetryPoint>? TelemetryDecoded;

    /// <summary>遥测队列，界面定时批量消费。</summary>
    ChannelReader<TelemetryPoint> Telemetry { get; }

    /// <summary>设备上报的告警队列（Modbus 模式下没有）。</summary>
    ChannelReader<AlarmEvent> Alarms { get; }

    /// <summary>
    /// 距上次确认链路正常的时间：自定义协议是收到下位机心跳，Modbus 是上次轮询成功。从未确认为 null。
    /// </summary>
    TimeSpan? SinceLastAlive { get; }

    /// <summary>打开后超过 3 秒没有确认过链路正常，界面据此报通信告警。</summary>
    bool IsLinkStale { get; }

    CommunicationStats GetStats();

    void ResetStats();

    Task OpenAsync(CancellationToken cancellationToken = default);

    Task CloseAsync();

    Task<CommandResult> SendRemoteCommandAsync(RemoteCommand command, CancellationToken cancellationToken = default);

    Task<CommandResult> SetSamplePeriodAsync(ushort periodMs, CancellationToken cancellationToken = default);
}

/// <summary>按参数表解码、能给出全部遥测参数的数据源（自定义协议）。</summary>
public interface IParameterSource
{
    ParameterSnapshot? LatestParameters { get; }
}

/// <summary>能提供原始帧字节的数据源（自定义协议），用于 Hex 面板。</summary>
public interface IRawFrameSource
{
    /// <summary>参数：方向（"RX"/"TX"）、命令字、完整帧字节。后台线程上触发。</summary>
    event Action<string, CommandCode, byte[]>? RawFrame;
}
