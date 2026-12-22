using TelemetryStation.Core.Abstractions;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Protocol.Payloads;
using TelemetryStation.Simulator;

namespace TelemetryStation.Infrastructure.Tests;

/// <summary>固件升级端到端测试：上位机通过真实 TCP 连接升级模拟下位机。</summary>
public sealed class FirmwareUpdateTests
{
    private static readonly SimulatorOptions Options = new() { TcpPort = 0, PeriodMs = 50 };
    private readonly DeviceModel _model = new(50, new Random(1), _ => { });

    private static FirmwareImage Image(int size, string version = "2.0.0")
    {
        var data = new byte[size];
        new Random(42).NextBytes(data);
        return new FirmwareImage(version, data);
    }

    [Fact]
    public async Task UpdatesAndReportsNewVersion()
    {
        await using var device = FakeDevice.Simulator(Options, _model);
        await using var source = device.CreateSource();
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.State == ConnectionState.Connected, "连接");
        Assert.Equal("1.0.0", await source.QueryFirmwareVersionAsync());

        var image = Image(100_001); // 最后一块不满 512 字节
        var progress = new ProgressLog();
        Assert.Equal("2.0.0", await source.UpdateFirmwareAsync(image, progress));

        Assert.Equal(image.Data, _model.Firmware.RunningImage);
        Assert.Equal("2.0.0", await source.QueryFirmwareVersionAsync());
        Assert.Equal(image.Data.Length, progress.Last.Sent);
        Assert.Equal(0, progress.Last.Recoveries);
    }

    [Fact]
    public async Task SurvivesLostAndCorruptedReplies()
    {
        var faulty = Options with { DropRate = 0.03, CorruptRate = 0.03, Split = true, Seed = 1 };
        await using var device = FakeDevice.Simulator(faulty, _model);
        await using var source = device.CreateSource();
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.State == ConnectionState.Connected, "连接");

        var image = Image(40_000);
        await source.UpdateFirmwareAsync(image).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(image.Data, _model.Firmware.RunningImage);
    }

    [Fact]
    public async Task ContinuesAfterDisconnectWithoutStartingOver()
    {
        await using var device = FakeDevice.Simulator(Options, _model);
        await using var source = device.CreateSource();
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.State == ConnectionState.Connected, "连接");

        var kicked = false;
        var wentBack = false;
        var last = 0;
        var progress = new ProgressLog(p =>
        {
            wentBack |= p.Sent < last;
            last = p.Sent;
            if (!kicked && p.Sent > 100_000)
            {
                kicked = true;
                device.Kick();
            }
        });
        var image = Image(300_000);
        await source.UpdateFirmwareAsync(image, progress).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(image.Data, _model.Firmware.RunningImage);
        Assert.True(device.Connections >= 2);
        Assert.False(wentBack);
    }

    [Fact]
    public async Task StartsOverWhenDeviceLosesUpdateState()
    {
        await using var device = FakeDevice.Simulator(Options, _model);
        await using var source = device.CreateSource();
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.State == ConnectionState.Connected, "连接");

        // 传到一半时另一份固件的 Begin 冲掉了接收区，相当于下位机重启后状态丢失。
        var reset = false;
        var image = Image(60_000);
        var progress = new ProgressLog(p =>
        {
            if (!reset && p.Sent > 20_000)
            {
                reset = true;
                _model.Firmware.Begin(0, new FirmwareBeginPayload(8, 0, "x"));
            }
        });
        await source.UpdateFirmwareAsync(image, progress);

        Assert.True(progress.Last.Recoveries >= 1);
        Assert.Equal(image.Data, _model.Firmware.RunningImage);
    }

    [Fact]
    public async Task CancelledUpdateResumesNextTime()
    {
        await using var device = FakeDevice.Simulator(Options, _model);
        await using var source = device.CreateSource();
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.State == ConnectionState.Connected, "连接");

        using var cts = new CancellationTokenSource();
        var image = Image(200_000);
        var first = new ProgressLog(p =>
        {
            if (p.Sent > 50_000)
            {
                cts.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.UpdateFirmwareAsync(image, first, cts.Token));
        Assert.Equal("1.0.0", _model.Firmware.RunningVersion);

        var second = new ProgressLog();
        await source.UpdateFirmwareAsync(image, second);
        Assert.True(second.Last.ResumedFrom > 50_000);
        Assert.Equal(image.Data, _model.Firmware.RunningImage);
    }

    [Fact]
    public async Task DifferentImageStartsOverInsteadOfResuming()
    {
        var store = _model.Firmware;
        store.Begin(1, new FirmwareBeginPayload(10, 1, "2.0.0"));
        Assert.Equal(4u, store.Write(2, new FirmwareDataPayload(0, new byte[4])).NextOffset);
        Assert.Equal(4u, store.Begin(3, new FirmwareBeginPayload(10, 1, "2.0.0")).NextOffset);
        Assert.Equal(0u, store.Begin(4, new FirmwareBeginPayload(10, 2, "2.0.0")).NextOffset);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task RejectsOversizedImage()
    {
        await using var device = FakeDevice.Simulator(Options, _model);
        await using var source = device.CreateSource();
        await source.OpenAsync();
        await Wait.UntilAsync(() => source.State == ConnectionState.Connected, "连接");
        await Assert.ThrowsAsync<FirmwareUpdateException>(() => source.UpdateFirmwareAsync(Image(FirmwareStore.Capacity + 1)));
    }

    /// <summary>同步回调的进度记录（Progress&lt;T&gt; 是异步投递的，测试里顺序不确定）。</summary>
    private sealed class ProgressLog(Action<FirmwareProgress>? onReport = null) : IProgress<FirmwareProgress>
    {
        public FirmwareProgress Last { get; private set; } = new(0, 0, 0, 0);

        public void Report(FirmwareProgress value)
        {
            Last = value;
            onReport?.Invoke(value);
        }
    }
}
