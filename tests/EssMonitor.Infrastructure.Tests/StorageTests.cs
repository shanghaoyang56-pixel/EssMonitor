using System.Globalization;
using System.Text;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Storage;
using EssMonitor.Protocol.Bms;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace EssMonitor.Infrastructure.Tests;

public sealed class StorageTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("ess-test-").FullName;

    private string DbPath => Path.Combine(_dir, "test.db");

    private static EssSample Sample(int second) =>
        new(T0.AddSeconds(second), 790.5, -45.6, 55.5, -36, -36.6, 3312, 3301, 28, 25, "Running", 123.4, 98.7);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public async Task RoundTripsAllRecordTypes()
    {
        var repo = new EssRepository(DbPath);
        await repo.InitializeAsync();
        var alarm = new AlarmEvent(T0, "CELL_OV_2", AlarmLevel.Critical, "单体过压", Recovered: true);
        var operation = new OperationLog(T0, "启动", "成功");
        await repo.WriteAsync([Sample(0), Sample(1) with { MeterKw = -3.5 }, Sample(100)], [alarm], [operation]);

        Assert.Equal([Sample(0), Sample(1) with { MeterKw = -3.5 }], await repo.QuerySamplesAsync(T0, T0.AddSeconds(50)));
        Assert.Equal(alarm, Assert.Single(await repo.QueryAlarmsAsync(T0, T0.AddSeconds(1))));
        Assert.Equal(operation, Assert.Single(await repo.QueryOperationsAsync(T0, T0.AddSeconds(1))));
    }

    [Fact]
    public async Task LongRangesAreDownsampled()
    {
        var repo = new EssRepository(DbPath);
        await repo.InitializeAsync();
        await repo.WriteAsync(Enumerable.Range(0, 10_000).Select(Sample).ToList(), [], []);

        var result = await repo.QuerySamplesAsync(T0, T0.AddSeconds(9_999), maxPoints: 500);

        Assert.InRange(result.Count, 450, 501);
        Assert.Equal(T0, result[0].Time);
        Assert.True(result.Zip(result.Skip(1)).All(p => p.First.Time < p.Second.Time));
    }

    [Fact]
    public async Task RecorderWritesRemainingDataOnDispose()
    {
        var repo = new EssRepository(DbPath);
        var recorder = new EssRecorder(repo, NullLogger<EssRecorder>.Instance);
        recorder.Start();
        for (var i = 0; i < 50; i++)
        {
            recorder.Post(Sample(i));
        }

        await recorder.DisposeAsync();
        Assert.Equal(50, (await repo.QuerySamplesAsync(T0, T0.AddHours(1))).Count);
    }

    [Fact]
    public async Task RecorderKeepsDataWhenDatabaseIsUnavailableAndRetries()
    {
        var repo = new EssRepository(DbPath);
        Directory.CreateDirectory(DbPath); // 用同名目录占住路径，让打开数据库失败
        var recorder = new EssRecorder(repo, NullLogger<EssRecorder>.Instance);
        recorder.Post(Sample(0));

        await recorder.FlushAsync();
        Assert.NotNull(recorder.LastError);

        Directory.Delete(DbPath);
        await recorder.FlushAsync();
        Assert.Null(recorder.LastError);
        Assert.Single(await repo.QuerySamplesAsync(T0, T0.AddHours(1)));
    }

    [Fact]
    public async Task CellVoltagesRoundTripAndAreDownsampled()
    {
        var repo = new EssRepository(DbPath);
        await repo.InitializeAsync();
        var cells = Enumerable.Range(0, 240).Select(i => (ushort)(3300 + i)).ToArray();
        await repo.WriteAsync([], [], [], Enumerable.Range(0, 100).Select(i => new CellSample(T0.AddSeconds(i * 30), cells)).ToList());

        var all = await repo.QueryCellsAsync(T0, T0.AddHours(1));
        Assert.Equal(100, all.Count);
        Assert.Equal(cells, all[0].CellsMv);
        Assert.InRange((await repo.QueryCellsAsync(T0, T0.AddHours(1), maxPoints: 20)).Count, 10, 21);
    }

    [Fact]
    public async Task RetentionRemovesOldMeasurementsButKeepsAlarms()
    {
        var repo = new EssRepository(DbPath);
        await repo.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-100);
        await repo.WriteAsync(
            Enumerable.Range(0, 6_000).Select(i => Sample(0) with { Time = old.AddSeconds(i) }).Append(Sample(0) with { Time = now }).ToList(),
            [new AlarmEvent(old, "CELL_OV_2", AlarmLevel.Critical, "旧告警")], [],
            [new CellSample(old, new ushort[240]), new CellSample(now, new ushort[240])]);

        await using (var recorder = new EssRecorder(repo, NullLogger<EssRecorder>.Instance) { RetentionDays = 30 })
        {
            recorder.Start();
            for (var i = 0; i < 100 && (await repo.QuerySamplesAsync(old, now)).Count != 1; i++)
            {
                await Task.Delay(50);
            }
        }

        Assert.Single(await repo.QuerySamplesAsync(old, now));
        Assert.Single(await repo.QueryCellsAsync(old, now));
        Assert.Single(await repo.QueryAlarmsAsync(old, now));
    }

    [Fact]
    public async Task UpgradesDatabaseCreatedByOlderVersion()
    {
        await using (var db = new SqliteConnection($"Data Source={DbPath}"))
        {
            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE sample (time INTEGER NOT NULL, voltage REAL NOT NULL, current REAL NOT NULL, soc REAL NOT NULL,
                    battery_kw REAL NOT NULL, grid_kw REAL NOT NULL, max_cell INTEGER NOT NULL, min_cell INTEGER NOT NULL,
                    max_temp REAL NOT NULL, min_temp REAL NOT NULL, state TEXT NOT NULL);
                INSERT INTO sample VALUES ({T0.ToUnixTimeMilliseconds()}, 790, 0, 50, 0, 0, 3300, 3290, 25, 24, 'Stopped');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var repo = new EssRepository(DbPath);
        await repo.InitializeAsync();
        await repo.InitializeAsync(); // 重复执行不出错
        await repo.WriteAsync([Sample(10)], [], []);

        var samples = await repo.QuerySamplesAsync(T0, T0.AddMinutes(1));
        Assert.Equal([0, 123.4], samples.Select(s => s.ChargedKwh));
    }

    [Fact]
    public void ExternalDbcReportsWhatIsMissing()
    {
        var path = Path.Combine(_dir, "bad.dbc");
        File.WriteAllText(path, "BO_ 100 BMS_Status: 8 BMS\n SG_ Soc : 0|8@1+ (1,0) [0|100] \"%\" EMS\n");
        var message = Assert.Throws<FormatException>(() => BmsProtocol.LoadExternal(path)).Message;
        Assert.Contains("BMS_Status.PackVoltage", message);
        Assert.Contains("EMS_Control", message);
        Assert.DoesNotContain("BMS_Status.Soc、", message);
    }

    [Fact]
    public async Task EnergyQuerySkipsRowsWithoutMeterReadings()
    {
        var repo = new EssRepository(DbPath);
        await repo.InitializeAsync();
        await repo.WriteAsync(Enumerable.Range(0, 300)
            .Select(i => Sample(i) with { ChargedKwh = i is > 100 and < 200 ? 0 : 1000 + i, DischargedKwh = 0 }).ToList(), [], []);

        var readings = await repo.QueryEnergyAsync(T0, T0.AddHours(1));
        Assert.Equal(4, readings.Count); // 5 分钟里第 3 分钟全部无效，其余每分钟一条
        Assert.All(readings, r => Assert.True(r.ChargedKwh >= 1000));
        Assert.Equal(readings.OrderBy(r => r.Time), readings);
    }

    [Fact]
    public async Task CsvHasBomAndUsesInvariantNumbers()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE"); // 德语系统的小数点是逗号，会破坏 CSV 分列
        try
        {
            var path = Path.Combine(_dir, "a.csv");
            await CsvExporter.ExportAsync([Sample(0), Sample(1) with { MeterKw = -3.5 }], path);

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal(lines[0].Split(',').Length, lines[1].Split(',').Length);
            Assert.Contains(",790.5,-45.6,", lines[1]);
            Assert.EndsWith("Running,", lines[1]); // 没接电表时留空，不写 0
            Assert.EndsWith("Running,-3.5", lines[2]);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void SettingsThatWouldDisableProtectionAreRejected()
    {
        var ok = new StationSettings();
        Assert.Null(ok.Validate());
        Assert.Contains("有效数字", (ok with { Thresholds = ok.Thresholds with { CellHighCriticalMv = double.NaN } }).Validate());
        Assert.Contains("有效数字", (ok with { MinSoc = double.NaN }).Validate());
        Assert.Contains("不能高于二级", (ok with { Thresholds = ok.Thresholds with { TemperatureHighWarning = 60 } }).Validate());
        Assert.Contains("端口", (ok with { PcsPort = 0 }).Validate());
        Assert.Contains("SOC", (ok with { MinSoc = 93 }).Validate());
    }

    [Fact]
    public void SettingsRoundTripAndSurviveCorruption()
    {
        var path = Path.Combine(_dir, "settings.json");
        var store = new SettingsStore(path);
        var settings = new StationSettings
        {
            CanPort = 1234, MinSoc = 15, Schedule = [new ScheduleSegment(TimeSpan.FromHours(22), TimeSpan.FromHours(6), -30)],
        };
        store.Save(settings);

        var loaded = store.Load();
        Assert.Equal((1234, 15d), (loaded.CanPort, loaded.MinSoc));
        Assert.Equal(settings.Schedule, loaded.Schedule);

        File.WriteAllText(path, "{ 损坏");
        Assert.Equal(9200, store.Load().CanPort);
    }
}
