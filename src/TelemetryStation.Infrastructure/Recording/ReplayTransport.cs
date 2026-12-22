using TelemetryStation.Core.Abstractions;

namespace TelemetryStation.Infrastructure.Recording;

/// <summary>
/// 把录制文件当作一个传输通道回放：按原来的时间间隔（除以倍速）送出收到过的字节，
/// 后面的解帧、统计、告警、曲线都和真实连接走同一条路径，适合复现现场问题。
/// </summary>
public sealed class ReplayTransport(string path, double speed) : ITransport
{
    private readonly double _speed = speed > 0 ? speed : throw new ArgumentOutOfRangeException(nameof(speed), "倍速必须大于 0");
    private readonly ReplayClock _clock = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private long _length = 1;
    private long _position;

    public string DisplayName => $"回放 {Path.GetFileName(path)} ×{_speed:0.##}";

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    /// <summary>当前回放到的录制时间，让遥测点带上原来的时间而不是现在的时间。</summary>
    public TimeProvider Clock => _clock;

    /// <summary>回放进度 0–1。</summary>
    public double Progress => (double)Interlocked.Read(ref _position) / _length;

    public event Action<ReadOnlyMemory<byte>>? DataReceived;

    public event Action<ConnectionState>? StateChanged;

    public Task OpenAsync(CancellationToken cancellationToken = default)
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }

        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        DateTimeOffset startedAt;
        try
        {
            startedAt = RecordingFile.ReadHeader(file);
        }
        catch
        {
            file.Dispose();
            throw;
        }

        _length = Math.Max(1, file.Length);
        _clock.Now = startedAt;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => PlayAsync(file, startedAt, ct), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task CloseAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync();
        await _loop!;
        _cts.Dispose();
        (_cts, _loop) = (null, null);
    }

    public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("回放模式不能发送指令");

    public async ValueTask DisposeAsync() => await CloseAsync();

    private async Task PlayAsync(FileStream file, DateTimeOffset startedAt, CancellationToken ct)
    {
        SetState(ConnectionState.Connected);
        try
        {
            await using (file)
            {
                var started = TimeProvider.System.GetTimestamp();
                while (await RecordingFile.ReadChunkAsync(file, ct) is { } chunk)
                {
                    // 按绝对时间点等待，每条的误差不会累积。
                    var wait = chunk.Elapsed / _speed - TimeProvider.System.GetElapsedTime(started);
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, ct);
                    }

                    ct.ThrowIfCancellationRequested();
                    Interlocked.Exchange(ref _position, file.Position);
                    if (chunk.Direction == FrameDirection.Received)
                    {
                        _clock.Now = startedAt + chunk.Elapsed;
                        DataReceived?.Invoke(chunk.Data);
                    }
                }

                Interlocked.Exchange(ref _position, _length);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }

        SetState(ConnectionState.Disconnected);
    }

    private void SetState(ConnectionState state)
    {
        if (State != state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }
    }

    /// <summary>只替换"现在几点"，计时仍用系统时钟。</summary>
    private sealed class ReplayClock : TimeProvider
    {
        private long _ticks;

        public DateTimeOffset Now
        {
            set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
        }

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    }
}
