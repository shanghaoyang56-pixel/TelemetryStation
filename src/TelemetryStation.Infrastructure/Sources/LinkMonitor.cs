namespace TelemetryStation.Infrastructure.Sources;

/// <summary>
/// 链路存活判定。从未收到过心跳时按打开 / 连上的时间计时，
/// 所以"连上了但对端一直不说话"也能发现，而不只是"说过话之后又沉默"。
/// </summary>
public sealed class LinkMonitor(TimeProvider time, TimeSpan timeout)
{
    private long _lastAlive;
    private long _openedAt;
    private long _connectedAt;

    /// <summary>距上次确认链路正常的时间；从未确认为 null。</summary>
    public TimeSpan? SinceLastAlive => Read(ref _lastAlive) is var t and not 0 ? time.GetElapsedTime(t) : null;

    /// <summary>打开之后超过时限没有确认过链路正常（不管底层连接是否还在），用于告警。</summary>
    public bool IsStale => Read(ref _openedAt) is var opened and not 0 && IsExpired(opened);

    /// <summary>当前这条连接超过时限没有确认过链路正常，用于决定是否断开重连。</summary>
    public bool IsConnectionDead => Read(ref _connectedAt) is var connected and not 0 && IsExpired(connected);

    public void OnOpened() => Interlocked.Exchange(ref _openedAt, time.GetTimestamp());

    public void OnConnected() => Interlocked.Exchange(ref _connectedAt, time.GetTimestamp());

    public void OnDisconnected() => Interlocked.Exchange(ref _connectedAt, 0);

    public void OnClosed()
    {
        Interlocked.Exchange(ref _openedAt, 0);
        Interlocked.Exchange(ref _connectedAt, 0);
    }

    public void MarkAlive() => Interlocked.Exchange(ref _lastAlive, time.GetTimestamp());

    private bool IsExpired(long since) => time.GetElapsedTime(Math.Max(since, Read(ref _lastAlive))) >= timeout;

    private static long Read(ref long location) => Interlocked.Read(ref location);
}
