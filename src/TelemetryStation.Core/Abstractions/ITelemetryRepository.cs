using TelemetryStation.Core.Models;

namespace TelemetryStation.Core.Abstractions;

/// <summary>
/// 遥测数据持久化，SQLite 实现见 Infrastructure/Storage。
/// </summary>
public interface ITelemetryRepository
{
    /// <summary>建表、建索引，可重复调用。</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>批量写入，一次一个事务。</summary>
    Task InsertBatchAsync(IReadOnlyList<TelemetryPoint> points, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按接收时间查询 [from, to] 内的遥测数据，按时间升序。
    /// 超过 maxPoints 时等间隔抽稀，保证历史曲线能流畅显示。
    /// </summary>
    Task<IReadOnlyList<TelemetryPoint>> QueryAsync(
        DateTimeOffset from, DateTimeOffset to, int maxPoints = 200_000, CancellationToken cancellationToken = default);

    /// <summary>[from, to] 内的遥测条数（不抽稀）。</summary>
    Task<long> CountAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    /// <summary>删除早于 cutoff 的遥测数据，返回删除条数。告警和指令记录不删。</summary>
    Task<long> DeleteTelemetryBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);

    Task InsertAlarmsAsync(IReadOnlyList<AlarmEvent> alarms, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AlarmEvent>> QueryAlarmsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    Task InsertCommandLogAsync(CommandLogEntry entry, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CommandLogEntry>> QueryCommandLogAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
