using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Storage;
using static TelemetryStation.Infrastructure.Tests.TestData;

namespace TelemetryStation.Infrastructure.Tests;

public sealed class SqliteTelemetryRepositoryTests : IAsyncLifetime, IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly SqliteTelemetryRepository _repo;

    public SqliteTelemetryRepositoryTests()
    {
        _repo = new SqliteTelemetryRepository(_db.Path);
    }

    public Task InitializeAsync() => _repo.InitializeAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task InitializeIsIdempotent()
    {
        await _repo.InitializeAsync();
        await _repo.InitializeAsync();
        Assert.True(File.Exists(_db.Path));
    }

    [Fact]
    public async Task InsertAndQueryRoundTrip()
    {
        var points = Enumerable.Range(0, 10)
            .Select(i => Point(i, temperature: 20 + i * 0.5, roll: -1.25, status: DeviceStatus.PayloadOn | DeviceStatus.LowVoltage))
            .ToList();
        await _repo.InsertBatchAsync(points);

        var result = await _repo.QueryAsync(T0, T0.AddSeconds(10));

        Assert.Equal(10, result.Count);
        for (var i = 0; i < points.Count; i++)
        {
            // 时间以毫秒精度存储
            Assert.Equal(points[i].ReceivedAt.ToUnixTimeMilliseconds(), result[i].ReceivedAt.ToUnixTimeMilliseconds());
            Assert.Equal(points[i] with { ReceivedAt = result[i].ReceivedAt }, result[i]);
        }
    }

    [Fact]
    public async Task QueryFiltersByTimeRangeInclusive()
    {
        await _repo.InsertBatchAsync(Enumerable.Range(0, 100).Select(i => Point(i)).ToList()); // 0~9.9 秒

        var result = await _repo.QueryAsync(T0.AddSeconds(2), T0.AddSeconds(3));

        Assert.Equal(11, result.Count); // 2.0, 2.1, ... 3.0
        Assert.Equal(20, result[0].Sequence);
        Assert.Equal(30, result[^1].Sequence);
        Assert.Equal(11, await _repo.CountAsync(T0.AddSeconds(2), T0.AddSeconds(3)));
    }

    [Fact]
    public async Task QueryDownsamplesWhenOverLimit()
    {
        await _repo.InsertBatchAsync(Enumerable.Range(0, 1000).Select(i => Point(i)).ToList());

        var result = await _repo.QueryAsync(T0, T0.AddHours(1), maxPoints: 100);

        Assert.Equal(100, result.Count);
        Assert.Equal(0, result[0].Sequence);
        Assert.Equal(10, result[1].Sequence); // 每 10 行取 1 行
        Assert.True(result.Zip(result.Skip(1)).All(pair => pair.First.ReceivedAt < pair.Second.ReceivedAt));
    }

    [Fact]
    public async Task EmptyRangeReturnsEmpty()
    {
        var result = await _repo.QueryAsync(T0, T0.AddHours(1));
        Assert.Empty(result);
    }

    [Fact]
    public async Task AlarmsRoundTrip()
    {
        AlarmEvent[] alarms =
        [
            new(T0, AlarmSource.Threshold, 0x82, "母线电压过低：6900 mV"),
            new(T0.AddSeconds(5), AlarmSource.Threshold, 0x82, "母线电压过低已恢复", Recovered: true),
            new(T0.AddSeconds(6), AlarmSource.Device, 0x01, "设备自检异常"),
        ];
        await _repo.InsertAlarmsAsync(alarms);

        var result = await _repo.QueryAlarmsAsync(T0, T0.AddSeconds(5));

        Assert.Equal(2, result.Count);
        Assert.Equal(alarms[0], result[0]);
        Assert.True(result[1].Recovered);
    }

    [Fact]
    public async Task CommandLogRoundTrip()
    {
        var entry = new CommandLogEntry(T0, "遥控 PayloadOn", 42, "Success", 2);
        await _repo.InsertCommandLogAsync(entry);

        var result = await _repo.QueryCommandLogAsync(T0.AddSeconds(-1), T0.AddSeconds(1));

        Assert.Equal(entry, Assert.Single(result));
    }

    [Fact]
    public async Task LargeBatchIsFast()
    {
        // 10 万条一个事务写入，正常应在几秒内完成；逐条自动提交会慢上百倍。
        var points = Enumerable.Range(0, 100_000).Select(i => Point(i)).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await _repo.InsertBatchAsync(points);
        sw.Stop();

        Assert.Equal(100_000, await _repo.CountAsync(T0, T0.AddDays(1)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"写入耗时 {sw.Elapsed}");
    }
}
