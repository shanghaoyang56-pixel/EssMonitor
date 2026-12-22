using System.Globalization;
using System.Text;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace EssMonitor.Infrastructure.Tests;

public sealed class StorageTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("ess-test-").FullName;

    private string DbPath => Path.Combine(_dir, "test.db");

    private static EssSample Sample(int second) =>
        new(T0.AddSeconds(second), 790.5, -45.6, 55.5, -36, -36.6, 3312, 3301, 28, 25, "Running");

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
        await repo.WriteAsync([Sample(0), Sample(1), Sample(100)], [alarm], [operation]);

        Assert.Equal([Sample(0), Sample(1)], await repo.QuerySamplesAsync(T0, T0.AddSeconds(50)));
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
    public async Task CsvHasBomAndUsesInvariantNumbers()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE"); // 德语系统的小数点是逗号，会破坏 CSV 分列
        try
        {
            var path = Path.Combine(_dir, "a.csv");
            await CsvExporter.ExportAsync([Sample(0)], path);

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal(lines[0].Split(',').Length, lines[1].Split(',').Length);
            Assert.Contains(",790.5,-45.6,", lines[1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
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
