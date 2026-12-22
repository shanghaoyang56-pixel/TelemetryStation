using System.Collections.Concurrent;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Sources;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;
using TelemetryStation.Simulator;

namespace TelemetryStation.Infrastructure.Tests;

/// <summary>自定义协议的端到端测试：上位机数据源通过真实 TCP 连接和下位机通信。</summary>
public sealed class FrameTelemetrySourceTests
{
    private static readonly HeartbeatOptions FastHeartbeat = new()
    {
        Interval = TimeSpan.FromMilliseconds(50),
        Timeout = TimeSpan.FromMilliseconds(300),
    };

    [Fact]
    public async Task ReceivesTelemetryAndExecutesCommands()
    {
        await using var device = FakeDevice.Simulator();
        await using var source = device.CreateSource();
        var points = new ConcurrentQueue<TelemetryPoint>();
        source.TelemetryDecoded += points.Enqueue;
        await source.OpenAsync();
        await Wait.UntilAsync(() => points.Count > 20, "收到遥测");

        Assert.True((await source.SendRemoteCommandAsync(RemoteCommand.PayloadOn)).Succeeded);
        await Wait.UntilAsync(() => points.Last().Status.HasFlag(DeviceStatus.PayloadOn), "载荷状态变化");
        Assert.True((await source.SetSamplePeriodAsync(20)).Succeeded);
        Assert.Equal(AckResult.InvalidArgument, (await source.SetSamplePeriodAsync(5)).Result);
        Assert.Equal(0, source.GetStats().FramesLost);
    }

    [Fact]
    public async Task StatisticsMatchInjectedFaults()
    {
        var options = new SimulatorOptions { TcpPort = 0, PeriodMs = 10, DropRate = 0.05, CorruptRate = 0.05, Split = true };
        await using var device = FakeDevice.Simulator(options);
        await using var source = device.CreateSource();
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.GetStats() is { FramesReceived: > 300, CrcErrors: > 5 }, "收到足够多的帧", 30_000);

        // 误码的帧没有通过校验，也体现为序号缺口，所以丢失数 ≥ CRC 错误数对应的帧数。
        var stats = source.GetStats();
        Assert.True(stats.FramesLost > 0);
        Assert.InRange(stats.ReceiveRate, 0.8, 0.97);
    }

    [Fact]
    public async Task ResetStatsClearsEveryCounter()
    {
        var options = new SimulatorOptions { TcpPort = 0, PeriodMs = 10, CorruptRate = 0.5 };
        await using var device = FakeDevice.Simulator(options);
        await using var source = device.CreateSource();
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.GetStats() is { CrcErrors: > 3, DiscardedBytes: > 50, FramesLost: > 3 }, "产生错误统计");
        await source.CloseAsync();

        source.ResetStats();
        Assert.Equal(CommunicationStats.Empty, source.GetStats());
    }

    [Fact]
    public async Task ReconnectsAfterPeerCloses()
    {
        await using var device = FakeDevice.Simulator();
        await using var source = device.CreateSource();
        var states = new ConcurrentQueue<ConnectionState>();
        source.StateChanged += states.Enqueue;
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.GetStats().FramesReceived > 5, "首次收到数据");

        device.Kick();
        await Wait.UntilAsync(() => device.Connections >= 2 && source.State == ConnectionState.Connected, "重连");
        var before = source.GetStats().FramesReceived;
        await Wait.UntilAsync(() => source.GetStats().FramesReceived > before + 5, "重连后继续收数据");
        Assert.Contains(ConnectionState.Reconnecting, states);
    }

    [Fact]
    public async Task SilentPeerIsReportedAndRetriedRepeatedly()
    {
        // 连得上但从不发心跳：以前既不告警也不重连；现在应该反复重连，并报链路超时。
        await using var device = FakeDevice.Scripted(_ => null);
        await using var source = device.CreateSource(FastHeartbeat);
        await source.OpenAsync();
        Assert.False(source.IsLinkStale);

        await Wait.UntilAsync(() => device.Connections >= 3, "多次重连");
        Assert.True(source.IsLinkStale);
        Assert.Null(source.SinceLastAlive);
    }

    [Fact]
    public async Task LinkRecoversWhenPeerStartsTalking()
    {
        var talking = false;
        await using var device = FakeDevice.Scripted(f =>
            talking && f.Command == CommandCode.Heartbeat ? FrameBuilder.Build(CommandCode.Heartbeat, 1, []) : null);
        await using var source = device.CreateSource(FastHeartbeat);
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.IsLinkStale, "链路超时");

        talking = true;
        await Wait.UntilAsync(() => !source.IsLinkStale, "链路恢复");
        var connections = device.Connections;
        await Task.Delay(600);
        Assert.Equal(connections, device.Connections); // 心跳正常后不再断开
    }
}
