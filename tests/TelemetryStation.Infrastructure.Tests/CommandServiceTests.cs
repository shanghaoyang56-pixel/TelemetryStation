using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Tests;

public sealed class CommandServiceTests : IDisposable
{
    private readonly LoopbackTransport _transport = new();
    private readonly AcquisitionService _acquisition;
    private readonly CommandService _commands;

    public CommandServiceTests()
    {
        _acquisition = new AcquisitionService(_transport, NullLogger<AcquisitionService>.Instance);
        _commands = new CommandService(_transport, _acquisition, NullLogger<CommandService>.Instance)
        {
            Timeout = TimeSpan.FromMilliseconds(100),
        };
    }

    public void Dispose()
    {
        _commands.Dispose();
        _acquisition.Dispose();
    }

    private static byte[] Ack(ushort sequence, AckResult result = AckResult.Success) =>
        FrameBuilder.Build(CommandCode.CommandAck, 1, new AckPayload(sequence, result).Encode());

    [Fact]
    public async Task ResendsWithSameSequenceUntilAcknowledged()
    {
        _transport.Respond = f => _transport.Sent.Count < 3 ? null : Ack(f.Sequence);

        var result = await _commands.SendRemoteCommandAsync(RemoteCommand.HeaterOn);

        Assert.True(result.Succeeded);
        Assert.Equal(3, result.Attempts);
        Assert.Single(_transport.Sent.Select(f => f.Sequence).Distinct()); // 下位机据此去重
    }

    [Fact]
    public async Task GivesUpAfterMaxAttempts()
    {
        var result = await _commands.SendRemoteCommandAsync(RemoteCommand.HeaterOn);

        Assert.True(result.TimedOut);
        Assert.Equal(3, _transport.Sent.Count);
    }

    [Fact]
    public async Task IgnoresAckForOtherSequence()
    {
        _transport.Respond = f => Ack((ushort)(f.Sequence + 100));
        Assert.True((await _commands.SendRemoteCommandAsync(RemoteCommand.HeaterOn)).TimedOut);
    }

    [Fact]
    public async Task ConcurrentCommandsMatchTheirOwnAcks()
    {
        _transport.Respond = f => Ack(f.Sequence, f.Command == CommandCode.SetParameter ? AckResult.Busy : AckResult.Success);

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => i % 2 == 0
            ? _commands.SendRemoteCommandAsync(RemoteCommand.PayloadOn)
            : _commands.SetSamplePeriodAsync(100)));

        Assert.All(results.Where((_, i) => i % 2 == 0), r => Assert.Equal(AckResult.Success, r.Result));
        Assert.All(results.Where((_, i) => i % 2 == 1), r => Assert.Equal(AckResult.Busy, r.Result));
    }

    /// <summary>内存里的传输：发出的帧交给 Respond，返回值当作收到的数据。</summary>
    private sealed class LoopbackTransport : ITransport
    {
        private readonly FrameParser _parser = new();

        public ConcurrentQueue<Frame> Sent { get; } = new();

        public Func<Frame, byte[]?> Respond { get; set; } = _ => null;

        public string DisplayName => "loopback";

        public ConnectionState State => ConnectionState.Connected;

        public event Action<ReadOnlyMemory<byte>>? DataReceived;

        public event Action<ConnectionState>? StateChanged;

        public Task OpenAsync(CancellationToken cancellationToken = default)
        {
            StateChanged?.Invoke(State);
            return Task.CompletedTask;
        }

        public Task CloseAsync() => Task.CompletedTask;

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            Frame frame;
            lock (_parser)
            {
                frame = _parser.Append(data.Span).Single();
            }

            Sent.Enqueue(frame);
            if (Respond(frame) is { } reply)
            {
                DataReceived?.Invoke(reply);
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
