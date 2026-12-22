using Dapper;
using Microsoft.Data.Sqlite;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;

namespace TelemetryStation.Infrastructure.Storage;

/// <summary>
/// SQLite 存储。时间统一存 Unix 毫秒（INTEGER），按 received_at 建索引做时间段查询。
/// 开启 WAL：写入时不阻塞读，历史查询和实时写入可以同时进行。
/// </summary>
public sealed class SqliteTelemetryRepository : ITelemetryRepository
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;

        CREATE TABLE IF NOT EXISTS telemetry (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            received_at  INTEGER NOT NULL,
            device_ts    INTEGER NOT NULL,
            seq          INTEGER NOT NULL,
            temperature  REAL    NOT NULL,
            voltage      INTEGER NOT NULL,
            current      INTEGER NOT NULL,
            roll         REAL    NOT NULL,
            pitch        REAL    NOT NULL,
            yaw          REAL    NOT NULL,
            status       INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_telemetry_received_at ON telemetry (received_at);

        CREATE TABLE IF NOT EXISTS alarm (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            occurred_at  INTEGER NOT NULL,
            source       INTEGER NOT NULL,
            code         INTEGER NOT NULL,
            message      TEXT    NOT NULL,
            recovered    INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_alarm_occurred_at ON alarm (occurred_at);

        CREATE TABLE IF NOT EXISTS command_log (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            sent_at      INTEGER NOT NULL,
            command      TEXT    NOT NULL,
            seq          INTEGER NOT NULL,
            result       TEXT    NOT NULL,
            attempts     INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_command_log_sent_at ON command_log (sent_at);
        """;

    private readonly string _connectionString;

    public SqliteTelemetryRepository(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(Schema, cancellationToken: cancellationToken));
    }

    public async Task InsertBatchAsync(IReadOnlyList<TelemetryPoint> points, CancellationToken cancellationToken = default)
    {
        if (points.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        // 复用同一条预编译语句，比 Dapper 逐条 Execute 快得多。
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO telemetry (received_at, device_ts, seq, temperature, voltage, current, roll, pitch, yaw, status)
            VALUES ($t, $d, $s, $temp, $v, $c, $r, $p, $y, $st)
            """;
        var pT = command.Parameters.Add("$t", SqliteType.Integer);
        var pD = command.Parameters.Add("$d", SqliteType.Integer);
        var pS = command.Parameters.Add("$s", SqliteType.Integer);
        var pTemp = command.Parameters.Add("$temp", SqliteType.Real);
        var pV = command.Parameters.Add("$v", SqliteType.Integer);
        var pC = command.Parameters.Add("$c", SqliteType.Integer);
        var pR = command.Parameters.Add("$r", SqliteType.Real);
        var pP = command.Parameters.Add("$p", SqliteType.Real);
        var pY = command.Parameters.Add("$y", SqliteType.Real);
        var pSt = command.Parameters.Add("$st", SqliteType.Integer);
        command.Prepare();

        foreach (var p in points)
        {
            pT.Value = p.ReceivedAt.ToUnixTimeMilliseconds();
            pD.Value = (long)p.DeviceTimestampMs;
            pS.Value = (int)p.Sequence;
            pTemp.Value = p.TemperatureC;
            pV.Value = p.VoltageMv;
            pC.Value = p.CurrentMa;
            pR.Value = p.RollDeg;
            pP.Value = p.PitchDeg;
            pY.Value = p.YawDeg;
            pSt.Value = (int)p.Status;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<long> CountAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM telemetry WHERE received_at BETWEEN @from AND @to",
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds() },
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<TelemetryPoint>> QueryAsync(
        DateTimeOffset from, DateTimeOffset to, int maxPoints = 200_000, CancellationToken cancellationToken = default)
    {
        var total = await CountAsync(from, to, cancellationToken);
        if (total == 0)
        {
            return [];
        }

        // 超出上限时按行号等间隔抽稀：每 step 行取 1 行。
        var step = Math.Max(1, (long)Math.Ceiling(total / (double)Math.Max(1, maxPoints)));

        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<TelemetryRow>(new CommandDefinition(
            """
            SELECT received_at AS ReceivedAt, device_ts AS DeviceTs, seq AS Seq, temperature AS Temperature,
                   voltage AS Voltage, current AS Current, roll AS Roll, pitch AS Pitch, yaw AS Yaw, status AS Status
            FROM (
                SELECT *, ROW_NUMBER() OVER (ORDER BY received_at, id) - 1 AS rn
                FROM telemetry
                WHERE received_at BETWEEN @from AND @to
            )
            WHERE rn % @step = 0
            ORDER BY received_at, id
            """,
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds(), step },
            cancellationToken: cancellationToken));

        return rows.Select(r => r.ToPoint()).ToList();
    }

    public async Task<long> DeleteTelemetryBeforeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        long total = 0;
        int deleted;
        do
        {
            // 分小批删除：一次删几百万行会长时间占着写锁，实时写入会被挡住。
            // 空出来的页由 SQLite 复用，所以文件不会继续变大，不需要 VACUUM。
            deleted = await connection.ExecuteAsync(new CommandDefinition(
                """
                DELETE FROM telemetry WHERE id IN
                    (SELECT id FROM telemetry WHERE received_at < @cutoff ORDER BY received_at LIMIT 5000)
                """,
                new { cutoff = cutoff.ToUnixTimeMilliseconds() },
                cancellationToken: cancellationToken));
            total += deleted;
        }
        while (deleted > 0);

        return total;
    }

    public async Task InsertAlarmsAsync(IReadOnlyList<AlarmEvent> alarms, CancellationToken cancellationToken = default)
    {
        if (alarms.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO alarm (occurred_at, source, code, message, recovered)
            VALUES (@OccurredAt, @Source, @Code, @Message, @Recovered)
            """,
            alarms.Select(a => new
            {
                OccurredAt = a.OccurredAt.ToUnixTimeMilliseconds(),
                Source = (int)a.Source,
                Code = (int)a.Code,
                a.Message,
                Recovered = a.Recovered ? 1 : 0,
            }),
            transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AlarmEvent>> QueryAlarmsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<AlarmRow>(new CommandDefinition(
            """
            SELECT occurred_at AS OccurredAt, source AS Source, code AS Code, message AS Message, recovered AS Recovered
            FROM alarm WHERE occurred_at BETWEEN @from AND @to ORDER BY occurred_at, id
            """,
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds() },
            cancellationToken: cancellationToken));

        return rows.Select(r => new AlarmEvent(
            DateTimeOffset.FromUnixTimeMilliseconds(r.OccurredAt), (AlarmSource)r.Source, (byte)r.Code, r.Message,
            r.Recovered != 0)).ToList();
    }

    public async Task InsertCommandLogAsync(CommandLogEntry entry, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO command_log (sent_at, command, seq, result, attempts)
            VALUES (@SentAt, @Command, @Seq, @Result, @Attempts)
            """,
            new
            {
                SentAt = entry.SentAt.ToUnixTimeMilliseconds(),
                entry.Command,
                Seq = (int)entry.Sequence,
                entry.Result,
                entry.Attempts,
            },
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<CommandLogEntry>> QueryCommandLogAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CommandRow>(new CommandDefinition(
            """
            SELECT sent_at AS SentAt, command AS Command, seq AS Seq, result AS Result, attempts AS Attempts
            FROM command_log WHERE sent_at BETWEEN @from AND @to ORDER BY sent_at, id
            """,
            new { from = from.ToUnixTimeMilliseconds(), to = to.ToUnixTimeMilliseconds() },
            cancellationToken: cancellationToken));

        return rows.Select(r => new CommandLogEntry(
            DateTimeOffset.FromUnixTimeMilliseconds(r.SentAt), r.Command, (ushort)r.Seq, r.Result, (int)r.Attempts)).ToList();
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private sealed class TelemetryRow
    {
        public long ReceivedAt { get; init; }
        public long DeviceTs { get; init; }
        public long Seq { get; init; }
        public double Temperature { get; init; }
        public long Voltage { get; init; }
        public long Current { get; init; }
        public double Roll { get; init; }
        public double Pitch { get; init; }
        public double Yaw { get; init; }
        public long Status { get; init; }

        public TelemetryPoint ToPoint() => new(
            (uint)DeviceTs,
            DateTimeOffset.FromUnixTimeMilliseconds(ReceivedAt),
            (ushort)Seq,
            Temperature,
            (int)Voltage,
            (int)Current,
            Roll,
            Pitch,
            Yaw,
            (DeviceStatus)Status);
    }

    private sealed class AlarmRow
    {
        public long OccurredAt { get; init; }
        public long Source { get; init; }
        public long Code { get; init; }
        public string Message { get; init; } = string.Empty;
        public long Recovered { get; init; }
    }

    private sealed class CommandRow
    {
        public long SentAt { get; init; }
        public string Command { get; init; } = string.Empty;
        public long Seq { get; init; }
        public string Result { get; init; } = string.Empty;
        public long Attempts { get; init; }
    }
}
