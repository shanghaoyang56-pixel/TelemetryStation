using TelemetryStation.Core.Models;

namespace TelemetryStation.Core.Abstractions;

/// <summary>
/// 遥测数据持久化。阶段 5 用 SQLite 实现。
/// </summary>
public interface ITelemetryRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>批量写入，一次一个事务。</summary>
    Task InsertBatchAsync(IReadOnlyList<TelemetryPoint> points, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TelemetryPoint>> QueryAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    Task InsertAlarmAsync(AlarmEvent alarm, CancellationToken cancellationToken = default);
}
