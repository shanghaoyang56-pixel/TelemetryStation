using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Services;

public sealed record CommandResult(ushort Sequence, AckResult? Result, int Attempts)
{
    public bool TimedOut => Result is null;

    public bool Succeeded => Result == AckResult.Success;
}

/// <summary>
/// 指令下发：带序号发送，按序号匹配应答，超时重发（默认 1 秒超时，最多 3 次）。
/// </summary>
public sealed class CommandService : IDisposable
{
    private readonly ITransport _transport;
    private readonly AcquisitionService _acquisition;
    private readonly ILogger<CommandService> _logger;
    private readonly SequenceGenerator _sequence = new();
    private readonly ConcurrentDictionary<ushort, TaskCompletionSource<AckResult>> _pending = new();

    public CommandService(ITransport transport, AcquisitionService acquisition, ILogger<CommandService> logger)
    {
        _transport = transport;
        _acquisition = acquisition;
        _logger = logger;
        _acquisition.AckReceived += OnAck;
    }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(1);

    public int MaxAttempts { get; init; } = 3;

    public Task<CommandResult> SendRemoteCommandAsync(RemoteCommand command, CancellationToken ct = default)
        => SendAsync(CommandCode.Command, new CommandPayload(command).Encode(), ct);

    public Task<CommandResult> SetSamplePeriodAsync(ushort periodMs, CancellationToken ct = default)
        => SendAsync(CommandCode.SetParameter, new SetParameterPayload(periodMs).Encode(), ct);

    /// <summary>每发出一帧时触发（含重发和心跳），参数是完整帧字节，用于原始帧 Hex 显示。</summary>
    public event Action<byte[]>? FrameSent;

    public Task SendHeartbeatAsync(CancellationToken ct = default)
        => SendRawAsync(FrameBuilder.Build(CommandCode.Heartbeat, _sequence.Next(), []), ct);

    private async Task SendRawAsync(byte[] frame, CancellationToken ct)
    {
        await _transport.SendAsync(frame, ct);
        FrameSent?.Invoke(frame);
    }

    public async Task<CommandResult> SendAsync(CommandCode command, byte[] payload, CancellationToken ct = default)
    {
        // 重发时沿用同一个序号，下位机可以据此去重。
        var sequence = _sequence.Next();
        var frame = FrameBuilder.Build(command, sequence, payload);
        var tcs = new TaskCompletionSource<AckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[sequence] = tcs;

        try
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                await SendRawAsync(frame, ct);
                try
                {
                    var result = await tcs.Task.WaitAsync(Timeout, ct);
                    return new CommandResult(sequence, result, attempt);
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning("指令 {Command} 序号 {Seq} 第 {Attempt} 次超时", command, sequence, attempt);
                }
            }

            return new CommandResult(sequence, null, MaxAttempts);
        }
        finally
        {
            _pending.TryRemove(sequence, out _);
        }
    }

    public void Dispose() => _acquisition.AckReceived -= OnAck;

    private void OnAck(AckPayload ack)
    {
        if (_pending.TryGetValue(ack.OriginalSequence, out var tcs))
        {
            tcs.TrySetResult(ack.Result);
        }
    }
}
