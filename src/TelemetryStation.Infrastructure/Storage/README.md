# Storage（阶段 5）

待实现：

- `SqliteTelemetryRepository : ITelemetryRepository`（Microsoft.Data.Sqlite + Dapper）
  - 表 `telemetry`、`alarm`、`command_log`
  - 从 `AcquisitionService.Telemetry` 队列攒批，每 500 ms 或满 200 条写一次事务，开启 WAL
- `CsvExporter`：按时间段导出历史数据
