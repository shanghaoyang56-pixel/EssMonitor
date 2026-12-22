using Dapper;
using EssMonitor.Core.Models;
using Microsoft.Data.Sqlite;

namespace EssMonitor.Infrastructure.Storage;

/// <summary>
/// SQLite 存储。时间存 Unix 毫秒并建索引；开启 WAL，写入时不阻塞历史查询。
/// </summary>
public sealed class EssRepository
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS sample (
            time INTEGER NOT NULL, voltage REAL NOT NULL, current REAL NOT NULL, soc REAL NOT NULL,
            battery_kw REAL NOT NULL, grid_kw REAL NOT NULL, max_cell INTEGER NOT NULL, min_cell INTEGER NOT NULL,
            max_temp REAL NOT NULL, min_temp REAL NOT NULL, state TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_sample_time ON sample (time);
        CREATE TABLE IF NOT EXISTS alarm (
            time INTEGER NOT NULL, code TEXT NOT NULL, level INTEGER NOT NULL, message TEXT NOT NULL, recovered INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_alarm_time ON alarm (time);
        CREATE TABLE IF NOT EXISTS operation (time INTEGER NOT NULL, action TEXT NOT NULL, result TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_operation_time ON operation (time);
        """;

    private readonly string _connectionString;

    public EssRepository(string path)
    {
        DatabasePath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync()
    {
        await using var db = await OpenAsync();
        await db.ExecuteAsync(Schema);
    }

    /// <summary>三类数据放在同一个事务里写入。</summary>
    public async Task WriteAsync(IReadOnlyList<EssSample> samples, IReadOnlyList<AlarmEvent> alarms, IReadOnlyList<OperationLog> operations)
    {
        await using var db = await OpenAsync();
        await using var tx = db.BeginTransaction();
        await db.ExecuteAsync(
            """
            INSERT INTO sample VALUES
            (@Time, @Voltage, @Current, @Soc, @BatteryPowerKw, @GridPowerKw, @MaxCellMv, @MinCellMv, @MaxTemperature, @MinTemperature, @State)
            """,
            samples.Select(s => new
            {
                Time = s.Time.ToUnixTimeMilliseconds(), s.Voltage, s.Current, s.Soc, s.BatteryPowerKw, s.GridPowerKw,
                s.MaxCellMv, s.MinCellMv, s.MaxTemperature, s.MinTemperature, s.State,
            }), tx);
        await db.ExecuteAsync("INSERT INTO alarm VALUES (@Time, @Code, @Level, @Message, @Recovered)",
            alarms.Select(a => new { Time = a.Time.ToUnixTimeMilliseconds(), a.Code, Level = (int)a.Level, a.Message, Recovered = a.Recovered ? 1 : 0 }), tx);
        await db.ExecuteAsync("INSERT INTO operation VALUES (@Time, @Action, @Result)",
            operations.Select(o => new { Time = o.Time.ToUnixTimeMilliseconds(), o.Action, o.Result }), tx);
        await tx.CommitAsync();
    }

    /// <summary>
    /// 查询 [from, to] 的运行数据。超过 maxPoints 时按时间等分成若干段、每段取第一条，避免一次加载过多数据。
    /// </summary>
    public async Task<IReadOnlyList<EssSample>> QuerySamplesAsync(DateTimeOffset from, DateTimeOffset to, int maxPoints = 20_000)
    {
        var range = new { From = from.ToUnixTimeMilliseconds(), To = to.ToUnixTimeMilliseconds() };
        await using var db = await OpenAsync();
        var count = await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sample WHERE time BETWEEN @From AND @To", range);
        var filter = count > maxPoints
            ? "SELECT *, MIN(time) FROM sample WHERE time BETWEEN @From AND @To GROUP BY (time - @From) / @Bucket ORDER BY time"
            : "SELECT * FROM sample WHERE time BETWEEN @From AND @To ORDER BY time";
        var bucket = Math.Max(1, (range.To - range.From + maxPoints) / maxPoints);

        var rows = await db.QueryAsync(filter, new { range.From, range.To, Bucket = bucket });
        return rows.Select(r => new EssSample(
            DateTimeOffset.FromUnixTimeMilliseconds((long)r.time), (double)r.voltage, (double)r.current, (double)r.soc,
            (double)r.battery_kw, (double)r.grid_kw, (int)(long)r.max_cell, (int)(long)r.min_cell,
            (double)r.max_temp, (double)r.min_temp, (string)r.state)).ToList();
    }

    public async Task<IReadOnlyList<AlarmEvent>> QueryAlarmsAsync(DateTimeOffset from, DateTimeOffset to)
    {
        await using var db = await OpenAsync();
        var rows = await db.QueryAsync("SELECT * FROM alarm WHERE time BETWEEN @From AND @To ORDER BY time DESC, rowid DESC LIMIT 2000",
            new { From = from.ToUnixTimeMilliseconds(), To = to.ToUnixTimeMilliseconds() });
        return rows.Select(r => new AlarmEvent(DateTimeOffset.FromUnixTimeMilliseconds((long)r.time), (string)r.code,
            (AlarmLevel)(int)(long)r.level, (string)r.message, (long)r.recovered != 0)).ToList();
    }

    public async Task<IReadOnlyList<OperationLog>> QueryOperationsAsync(DateTimeOffset from, DateTimeOffset to)
    {
        await using var db = await OpenAsync();
        var rows = await db.QueryAsync("SELECT * FROM operation WHERE time BETWEEN @From AND @To ORDER BY time DESC, rowid DESC LIMIT 2000",
            new { From = from.ToUnixTimeMilliseconds(), To = to.ToUnixTimeMilliseconds() });
        return rows.Select(r => new OperationLog(
            DateTimeOffset.FromUnixTimeMilliseconds((long)r.time), (string)r.action, (string)r.result)).ToList();
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }
}
