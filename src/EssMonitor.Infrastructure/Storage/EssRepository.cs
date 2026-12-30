using System.Buffers.Binary;
using Dapper;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Analysis;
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
            max_temp REAL NOT NULL, min_temp REAL NOT NULL, state TEXT NOT NULL,
            charged REAL NOT NULL DEFAULT 0, discharged REAL NOT NULL DEFAULT 0, meter_kw REAL
        );
        CREATE INDEX IF NOT EXISTS ix_sample_time ON sample (time);
        CREATE TABLE IF NOT EXISTS cell_sample (time INTEGER PRIMARY KEY, cells BLOB NOT NULL);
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

        // 旧版本建的表没有电量和并网点功率列，补上；已有数据的电量记为 0，报表会跳过。
        var columns = (await db.QueryAsync<string>("SELECT name FROM pragma_table_info('sample')")).ToHashSet();
        foreach (var column in new[] { "charged", "discharged" }.Where(c => !columns.Contains(c)))
        {
            await db.ExecuteAsync($"ALTER TABLE sample ADD COLUMN {column} REAL NOT NULL DEFAULT 0");
        }

        if (!columns.Contains("meter_kw"))
        {
            await db.ExecuteAsync("ALTER TABLE sample ADD COLUMN meter_kw REAL");
        }
    }

    /// <summary>各类数据放在同一个事务里写入。</summary>
    public async Task WriteAsync(IReadOnlyList<EssSample> samples, IReadOnlyList<AlarmEvent> alarms, IReadOnlyList<OperationLog> operations,
        IReadOnlyList<CellSample>? cells = null)
    {
        await using var db = await OpenAsync();
        await using var tx = db.BeginTransaction();
        await db.ExecuteAsync(
            """
            INSERT INTO sample
            (time, voltage, current, soc, battery_kw, grid_kw, max_cell, min_cell, max_temp, min_temp, state, charged, discharged, meter_kw) VALUES
            (@Time, @Voltage, @Current, @Soc, @BatteryPowerKw, @GridPowerKw, @MaxCellMv, @MinCellMv, @MaxTemperature, @MinTemperature, @State,
             @ChargedKwh, @DischargedKwh, @MeterKw)
            """,
            samples.Select(s => new
            {
                Time = s.Time.ToUnixTimeMilliseconds(), s.Voltage, s.Current, s.Soc, s.BatteryPowerKw, s.GridPowerKw,
                s.MaxCellMv, s.MinCellMv, s.MaxTemperature, s.MinTemperature, s.State, s.ChargedKwh, s.DischargedKwh, s.MeterKw,
            }), tx);
        await db.ExecuteAsync("INSERT INTO alarm VALUES (@Time, @Code, @Level, @Message, @Recovered)",
            alarms.Select(a => new { Time = a.Time.ToUnixTimeMilliseconds(), a.Code, Level = (int)a.Level, a.Message, Recovered = a.Recovered ? 1 : 0 }), tx);
        await db.ExecuteAsync("INSERT INTO operation VALUES (@Time, @Action, @Result)",
            operations.Select(o => new { Time = o.Time.ToUnixTimeMilliseconds(), o.Action, o.Result }), tx);
        await db.ExecuteAsync("INSERT OR REPLACE INTO cell_sample VALUES (@Time, @Cells)",
            (cells ?? []).Select(c => new { Time = c.Time.ToUnixTimeMilliseconds(), Cells = EncodeCells(c.CellsMv) }), tx);
        await tx.CommitAsync();
    }

    /// <summary>
    /// 查询一段时间的全部电芯电压，超过 maxPoints 时等间隔抽取。
    /// 240 节存成一个 480 字节的 BLOB：按列存要 240 列，按行存一天就有几十万行，而使用时总是整组读取。
    /// </summary>
    public async Task<IReadOnlyList<CellSample>> QueryCellsAsync(DateTimeOffset from, DateTimeOffset to, int maxPoints = 2_000)
    {
        var range = new { From = from.ToUnixTimeMilliseconds(), To = to.ToUnixTimeMilliseconds() };
        await using var db = await OpenAsync();
        var bucket = Math.Max(1, (range.To - range.From + maxPoints) / maxPoints);
        var rows = await db.QueryAsync<(long Time, byte[] Cells)>(
            """
            SELECT time, cells FROM cell_sample WHERE time IN
                (SELECT MIN(time) FROM cell_sample WHERE time BETWEEN @From AND @To GROUP BY (time - @From) / @Bucket)
            ORDER BY time
            """, new { range.From, range.To, Bucket = bucket });
        return rows.Select(r => new CellSample(DateTimeOffset.FromUnixTimeMilliseconds(r.Time), DecodeCells(r.Cells))).ToList();
    }

    /// <summary>
    /// 每分钟取一条累计电量。PCS 离线时记录的是 0、旧版本数据也是 0，都排除掉，否则会被当成表底清零。
    /// </summary>
    public async Task<IReadOnlyList<EnergyReading>> QueryEnergyAsync(DateTimeOffset from, DateTimeOffset to)
    {
        await using var db = await OpenAsync();
        var rows = await db.QueryAsync<(long Time, double Charged, double Discharged, double Soc)>(
            """
            SELECT MIN(time), charged, discharged, soc FROM sample
            WHERE time BETWEEN @From AND @To AND charged + discharged > 0
            GROUP BY time / 60000 ORDER BY time
            """, new { From = from.ToUnixTimeMilliseconds(), To = to.ToUnixTimeMilliseconds() });
        return rows.Select(r => new EnergyReading(DateTimeOffset.FromUnixTimeMilliseconds(r.Time), r.Charged, r.Discharged, r.Soc)).ToList();
    }

    /// <summary>删除早于 cutoff 的运行数据和单体电压，返回删除的行数。</summary>
    public async Task<long> DeleteBeforeAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        long total = 0;
        foreach (var table in new[] { "sample", "cell_sample" })
        {
            int deleted;
            do
            {
                // 分小批删除，每批单独提交，不会长时间占着写锁挡住实时写入。空出来的页由 SQLite 复用，不需要 VACUUM。
                ct.ThrowIfCancellationRequested();
                await using var db = await OpenAsync();
                deleted = await db.ExecuteAsync(
                    $"DELETE FROM {table} WHERE rowid IN (SELECT rowid FROM {table} WHERE time < @Cutoff ORDER BY time LIMIT 5000)",
                    new { Cutoff = cutoff.ToUnixTimeMilliseconds() });
                total += deleted;
            }
            while (deleted > 0);
        }

        return total;
    }

    private static byte[] EncodeCells(IReadOnlyList<ushort> cells)
    {
        var bytes = new byte[cells.Count * 2];
        for (var i = 0; i < cells.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), cells[i]);
        }

        return bytes;
    }

    private static ushort[] DecodeCells(byte[] bytes)
    {
        var cells = new ushort[bytes.Length / 2];
        for (var i = 0; i < cells.Length; i++)
        {
            cells[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2));
        }

        return cells;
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
            (double)r.max_temp, (double)r.min_temp, (string)r.state, (double)r.charged, (double)r.discharged, (double?)r.meter_kw)).ToList();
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
