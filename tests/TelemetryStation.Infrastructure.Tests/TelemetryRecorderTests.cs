using Microsoft.Extensions.Logging.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Storage;
using static TelemetryStation.Infrastructure.Tests.TestData;

namespace TelemetryStation.Infrastructure.Tests;

public sealed class TelemetryRecorderTests : IDisposable
{
    private readonly TempDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private (SqliteTelemetryRepository Repo, TelemetryRecorder Recorder) Create(RecorderOptions? options = null)
    {
        var repo = new SqliteTelemetryRepository(_db.Path);
        var recorder = new TelemetryRecorder(repo, NullLogger<TelemetryRecorder>.Instance, options);
        return (repo, recorder);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("等待条件超时");
            }

            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task FlushesPartialBatchAfterInterval()
    {
        var (repo, recorder) = Create(new RecorderOptions { BatchSize = 1000, FlushInterval = TimeSpan.FromMilliseconds(100) });
        await recorder.StartAsync(CancellationToken.None);
        await recorder.Initialized;

        for (var i = 0; i < 5; i++)
        {
            recorder.Post(Point(i));
        }

        // 不满一批，但 100 ms 后也应写入。
        await WaitUntilAsync(() => recorder.Written == 5);
        Assert.Equal(5, await repo.CountAsync(T0, T0.AddDays(1)));

        await recorder.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task WritesInBatchesUnderLoad()
    {
        var (repo, recorder) = Create(new RecorderOptions { BatchSize = 200, FlushInterval = TimeSpan.FromSeconds(5) });
        await recorder.StartAsync(CancellationToken.None);
        await recorder.Initialized;

        for (var i = 0; i < 1000; i++)
        {
            recorder.Post(Point(i));
        }

        // 间隔设成 5 秒，能很快写完说明是按满批触发的。
        await WaitUntilAsync(() => recorder.Written == 1000, timeoutMs: 3000);
        await recorder.StopAsync(CancellationToken.None);
        Assert.Equal(1000, await repo.CountAsync(T0, T0.AddDays(1)));
    }

    [Fact]
    public async Task StopFlushesRemainingData()
    {
        var (repo, recorder) = Create(new RecorderOptions { BatchSize = 10_000, FlushInterval = TimeSpan.FromMinutes(1) });
        await recorder.StartAsync(CancellationToken.None);
        await recorder.Initialized;

        for (var i = 0; i < 123; i++)
        {
            recorder.Post(Point(i));
        }

        recorder.Post(new AlarmEvent(T0, AlarmSource.Threshold, 0x81, "温度过高"));
        recorder.Post(new CommandLogEntry(T0, "复位", 1, "Success", 1));

        await recorder.StopAsync(CancellationToken.None);

        Assert.Equal(123, await repo.CountAsync(T0, T0.AddDays(1)));
        Assert.Single(await repo.QueryAlarmsAsync(T0, T0.AddDays(1)));
        Assert.Single(await repo.QueryCommandLogAsync(T0, T0.AddDays(1)));
    }

    [Fact]
    public async Task RecordingCanBePaused()
    {
        var (repo, recorder) = Create(new RecorderOptions { FlushInterval = TimeSpan.FromMilliseconds(50) });
        await recorder.StartAsync(CancellationToken.None);
        await recorder.Initialized;

        recorder.IsRecording = false;
        recorder.Post(Point(0));
        recorder.IsRecording = true;
        recorder.Post(Point(1));

        await recorder.StopAsync(CancellationToken.None);
        var stored = await repo.QueryAsync(T0, T0.AddDays(1));
        Assert.Equal(1, Assert.Single(stored).Sequence);
    }

    [Fact]
    public async Task DeletesOnlyTelemetryOlderThanRetention()
    {
        var (repo, recorder) = Create(new RecorderOptions { FlushInterval = TimeSpan.FromMilliseconds(50) });
        var now = DateTimeOffset.UtcNow;
        await repo.InitializeAsync();
        await repo.InsertBatchAsync(Enumerable.Range(0, 12_000)
            .Select(i => Point(i) with { ReceivedAt = now.AddDays(-10).AddMilliseconds(i) }).ToList());
        await repo.InsertBatchAsync([Point() with { ReceivedAt = now.AddDays(-1) }]);
        await repo.InsertAlarmsAsync([new AlarmEvent(now.AddDays(-10), AlarmSource.Device, 1, "旧告警")]);

        recorder.RetentionDays = 7;
        await recorder.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && await repo.CountAsync(now.AddYears(-1), now) != 1; i++)
        {
            await Task.Delay(50);
        }

        await recorder.StopAsync(CancellationToken.None);
        Assert.Equal(1, await repo.CountAsync(now.AddYears(-1), now));
        Assert.Single(await repo.QueryAlarmsAsync(now.AddYears(-1), now));
    }
}
