using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Recording;
using TelemetryStation.Infrastructure.Sources;
using TelemetryStation.Protocol.Payloads;
using TelemetryStation.Simulator;

namespace TelemetryStation.Infrastructure.Tests;

public sealed class RecordingTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"rec-{Guid.NewGuid():N}{RecordingFile.Extension}");
    private readonly TelemetrySourceFactory _factory = new(NullLoggerFactory.Instance, TimeProvider.System);

    public void Dispose() => File.Delete(_path);

    private ITelemetrySource Replay(double speed) =>
        _factory.Create(new SourceSettings { Kind = SourceKind.Replay, ReplayFile = _path, ReplaySpeed = speed });

    [Fact]
    public async Task ReplayReproducesRecordedSession()
    {
        // 带误码和拆包录一段，回放应得到完全相同的数据和统计。
        var options = new SimulatorOptions { TcpPort = 0, PeriodMs = 10, CorruptRate = 0.1, Split = true };
        await using var device = FakeDevice.Simulator(options);
        var live = device.CreateSource();
        var recorded = new ConcurrentQueue<TelemetryPoint>();
        live.TelemetryDecoded += recorded.Enqueue;
        live.StartRecording(_path);
        await live.OpenAsync();
        await Wait.UntilAsync(() => recorded.Count > 100 && live.GetStats().CrcErrors > 3, "录制足够的数据");
        await live.CloseAsync();
        var liveStats = live.GetStats();
        Assert.True(live.StopRecording() > 1000);
        await live.DisposeAsync();

        await using var replay = Replay(100);
        var replayed = new ConcurrentQueue<TelemetryPoint>();
        replay.TelemetryDecoded += replayed.Enqueue;
        await replay.OpenAsync();
        await Wait.UntilAsync(() => replay.State == ConnectionState.Disconnected && replayed.Count >= recorded.Count, "回放结束");

        Assert.Equal(recorded.Select(p => (p.Sequence, p.VoltageMv, p.RollDeg)), replayed.Select(p => (p.Sequence, p.VoltageMv, p.RollDeg)));
        Assert.Equal(liveStats.CrcErrors, replay.GetStats().CrcErrors);

        // 时间也是录制时的时间，而不是回放时的。
        var drift = replayed.Last().ReceivedAt - recorded.Last().ReceivedAt;
        Assert.InRange(drift.TotalMilliseconds, -200, 200);
    }

    [Fact]
    public async Task ReplayRejectsCommandsAndNeverReportsLinkTimeout()
    {
        using (var writer = new RecordingWriter(_path))
        {
            writer.Write(FrameDirection.Received, [1, 2, 3]);
        }

        await using var replay = Replay(1);
        await replay.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => replay.SendRemoteCommandAsync(RemoteCommand.PayloadOn));
        await Task.Delay(100);
        Assert.False(replay.IsLinkStale);
    }

    [Fact]
    public async Task ReadsUpToTruncatedTail()
    {
        using (var writer = new RecordingWriter(_path))
        {
            writer.Write(FrameDirection.Received, [1, 2, 3]);
            writer.Write(FrameDirection.Sent, [4, 5, 6, 7]);
        }

        await using (var file = new FileStream(_path, FileMode.Open, FileAccess.Write))
        {
            file.SetLength(file.Length - 2); // 模拟写到一半断电
        }

        await using var stream = File.OpenRead(_path);
        RecordingFile.ReadHeader(stream);
        Assert.Equal(new byte[] { 1, 2, 3 }, (await RecordingFile.ReadChunkAsync(stream))!.Data);
        Assert.Null(await RecordingFile.ReadChunkAsync(stream));
    }

    [Fact]
    public async Task RejectsOtherFiles()
    {
        await File.WriteAllTextAsync(_path, "这不是录制文件，只是一段普通文本");
        await using var replay = Replay(1);
        await Assert.ThrowsAsync<InvalidDataException>(() => replay.OpenAsync());
    }

    [Fact]
    public async Task DecodesExtraParametersWithExtendedDefinition()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "docs", "telemetry-extended.json")))
        {
            root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("找不到 docs 目录");
        }

        await using var device = FakeDevice.Simulator(new SimulatorOptions { TcpPort = 0, PeriodMs = 10, Extended = true });
        await using var source = _factory.Create(new SourceSettings
        {
            TcpPort = device.Port,
            DefinitionFile = Path.Combine(root, "docs", "telemetry-extended.json"),
        });
        await source.OpenAsync();
        var parameters = Assert.IsAssignableFrom<IParameterSource>(source);
        await Wait.UntilAsync(() => parameters.LatestParameters is not null, "收到遥测");

        var snapshot = parameters.LatestParameters!;
        double Value(string key) => snapshot.Values[snapshot.Definition.Parameters.ToList().FindIndex(p => p.Key == key)];
        Assert.InRange(Value("soc"), 0, 100);
        Assert.InRange(Value("rssi"), -100, -40);
        Assert.Equal(Value("temperature") + 8.25, Value("gyroTemp"), 3);
    }
}
