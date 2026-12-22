using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;

namespace TelemetryStation.Infrastructure.Storage;

public sealed record RecorderOptions
{
    /// <summary>攒满多少条写一次。</summary>
    public int BatchSize { get; init; } = 200;

    /// <summary>最长等多久写一次（不满一批也写）。</summary>
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>待写队列上限，数据库跟不上时丢弃最旧的数据，保证内存不爆。</summary>
    public int MaxPending { get; init; } = 100_000;

    /// <summary>多久清理一次过期数据。</summary>
    public TimeSpan CleanupInterval { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>
/// 后台写库服务：接收线程只调用 Post 入队（不阻塞），
/// 后台循环每满 BatchSize 条或每隔 FlushInterval 批量写一次事务。
/// 停止时把剩余数据写完再退出。
/// </summary>
public sealed class TelemetryRecorder : BackgroundService
{
    private readonly ITelemetryRepository _repository;
    private readonly ILogger<TelemetryRecorder> _logger;
    private readonly RecorderOptions _options;
    private readonly Channel<TelemetryPoint> _telemetry;
    private readonly Channel<AlarmEvent> _alarms = Channel.CreateUnbounded<AlarmEvent>();
    private readonly Channel<CommandLogEntry> _commands = Channel.CreateUnbounded<CommandLogEntry>();
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TimeProvider _time;
    private long _nextCleanup;
    private volatile int _retentionDays;
    private long _written;
    private long _dropped;
    private volatile bool _isRecording = true;

    public TelemetryRecorder(ITelemetryRepository repository, ILogger<TelemetryRecorder> logger, RecorderOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _repository = repository;
        _logger = logger;
        _options = options ?? new RecorderOptions();
        _telemetry = Channel.CreateBounded<TelemetryPoint>(
            new BoundedChannelOptions(_options.MaxPending) { FullMode = BoundedChannelFullMode.DropOldest },
            _ => Interlocked.Increment(ref _dropped));
    }

    /// <summary>是否记录遥测数据。告警和指令日志始终记录。</summary>
    public bool IsRecording
    {
        get => _isRecording;
        set => _isRecording = value;
    }

    /// <summary>遥测保留天数，0 表示永久保留。修改后在下一次写库时立即清理一次。</summary>
    public int RetentionDays
    {
        get => _retentionDays;
        set
        {
            _retentionDays = Math.Max(0, value);
            Interlocked.Exchange(ref _nextCleanup, 0);
        }
    }

    /// <summary>已写入数据库的遥测条数。</summary>
    public long Written => Interlocked.Read(ref _written);

    /// <summary>因队列满被丢弃的条数。</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>还在队列里等待写入的遥测条数。</summary>
    public int Pending => _telemetry.Reader.Count;

    /// <summary>最近一次写库失败的原因；成功写入后清空。</summary>
    public string? LastError { get; private set; }

    /// <summary>数据库初始化（建表）完成。</summary>
    public Task Initialized => _initialized.Task;

    public void Post(TelemetryPoint point)
    {
        if (_isRecording)
        {
            _telemetry.Writer.TryWrite(point);
        }
    }

    public void Post(AlarmEvent alarm) => _alarms.Writer.TryWrite(alarm);

    public void Post(CommandLogEntry entry) => _commands.Writer.TryWrite(entry);

    /// <remarks>
    /// 放到线程池上跑：BackgroundService 的 ExecuteAsync 是在调用 StartAsync 的线程上开始的，
    /// 在 WPF 里那就是 UI 线程，后续 await 会回到 UI 线程上执行写库，拖慢界面。
    /// </remarks>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.Run(() => RunAsync(stoppingToken), CancellationToken.None);

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _repository.InitializeAsync(stoppingToken);
            _initialized.TrySetResult();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 数据库不可用时只停用记录功能，不让整个程序退出，采集和显示照常工作。
            _initialized.TrySetException(ex);
            LastError = $"数据库初始化失败：{ex.Message}";
            _logger.LogError(ex, "数据库初始化失败，记录功能停用");
            return;
        }

        var batch = new List<TelemetryPoint>(_options.BatchSize);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await FillBatchAsync(batch, stoppingToken);
                await FlushAsync(batch, CancellationToken.None);
                await CleanupIfDueAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        // 退出前把剩下的全部写完。
        while (_telemetry.Reader.TryRead(out var point))
        {
            batch.Add(point);
            if (batch.Count >= _options.BatchSize)
            {
                await FlushAsync(batch, CancellationToken.None);
            }
        }

        await FlushAsync(batch, CancellationToken.None);
    }

    /// <summary>攒一批：满 BatchSize 条立即返回，否则最多等 FlushInterval。</summary>
    private async Task FillBatchAsync(List<TelemetryPoint> batch, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(_options.FlushInterval);

        while (batch.Count < _options.BatchSize)
        {
            if (_telemetry.Reader.TryRead(out var point))
            {
                batch.Add(point);
                continue;
            }

            try
            {
                if (!await _telemetry.Reader.WaitToReadAsync(timeout.Token))
                {
                    return; // 通道已关闭
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                return; // 到时间了，不满一批也写
            }
        }
    }

    private async Task FlushAsync(List<TelemetryPoint> batch, CancellationToken ct)
    {
        var alarms = Drain(_alarms);
        var commands = Drain(_commands);
        if (batch.Count == 0 && alarms.Count == 0 && commands.Count == 0)
        {
            return;
        }

        try
        {
            if (batch.Count > 0)
            {
                await _repository.InsertBatchAsync(batch, ct);
                Interlocked.Add(ref _written, batch.Count);
            }

            if (alarms.Count > 0)
            {
                await _repository.InsertAlarmsAsync(alarms, ct);
            }

            foreach (var entry in commands)
            {
                await _repository.InsertCommandLogAsync(entry, ct);
            }

            LastError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 写库失败（磁盘满、文件被占用等）只记日志、丢弃这一批，不让采集停下来。
            LastError = ex.Message;
            _logger.LogError(ex, "写库失败，丢弃 {Count} 条遥测", batch.Count);
            Interlocked.Add(ref _dropped, batch.Count);
        }
        finally
        {
            batch.Clear();
        }
    }

    private async Task CleanupIfDueAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_retentionDays == 0 || now.ToUnixTimeMilliseconds() < Interlocked.Read(ref _nextCleanup))
        {
            return;
        }

        Interlocked.Exchange(ref _nextCleanup, (now + _options.CleanupInterval).ToUnixTimeMilliseconds());
        try
        {
            var deleted = await _repository.DeleteTelemetryBeforeAsync(now.AddDays(-_retentionDays), ct);
            if (deleted > 0)
            {
                _logger.LogInformation("已清理 {Count} 条超过 {Days} 天的遥测", deleted, _retentionDays);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "清理过期数据失败");
        }
    }

    private static List<T> Drain<T>(Channel<T> channel)
    {
        var items = new List<T>();
        while (channel.Reader.TryRead(out var item))
        {
            items.Add(item);
        }

        return items;
    }
}
