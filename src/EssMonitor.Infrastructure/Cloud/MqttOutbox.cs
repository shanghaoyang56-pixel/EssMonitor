using Dapper;
using Microsoft.Data.Sqlite;

namespace EssMonitor.Infrastructure.Cloud;

public sealed record OutboxMessage(string Topic, string Payload, bool Important);

/// <summary>
/// 待上报消息的持久化队列。先落库再发送，云平台确认收到后才删除，所以断网、程序重启都不丢数据。
/// </summary>
public sealed class MqttOutbox(string databasePath)
{
    private readonly string _connectionString =
        new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();

    /// <summary>最多缓存多少条，超出时先丢最旧的遥测，告警保留。默认约为 5 秒一条、连续断网 11 天。</summary>
    public int Capacity { get; init; } = 200_000;

    public async Task InitializeAsync()
    {
        await using var db = await OpenAsync();
        await db.ExecuteAsync(
            """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS outbox (
                id INTEGER PRIMARY KEY AUTOINCREMENT, topic TEXT NOT NULL, payload TEXT NOT NULL, important INTEGER NOT NULL
            );
            """);
    }

    public async Task AddAsync(IReadOnlyList<OutboxMessage> messages)
    {
        await using var db = await OpenAsync();
        await using var tx = db.BeginTransaction();
        await db.ExecuteAsync("INSERT INTO outbox (topic, payload, important) VALUES (@Topic, @Payload, @Important)",
            messages.Select(m => new { m.Topic, m.Payload, Important = m.Important ? 1 : 0 }), tx);
        var excess = await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM outbox", transaction: tx) - Capacity;
        if (excess > 0)
        {
            await db.ExecuteAsync("DELETE FROM outbox WHERE id IN (SELECT id FROM outbox ORDER BY important, id LIMIT @excess)", new { excess }, tx);
        }

        await tx.CommitAsync();
    }

    public async Task<IReadOnlyList<(long Id, string Topic, string Payload)>> PeekAsync(int count)
    {
        await using var db = await OpenAsync();
        return (await db.QueryAsync<(long, string, string)>("SELECT id, topic, payload FROM outbox ORDER BY id LIMIT @count", new { count })).ToList();
    }

    /// <summary>删除 id 不大于 lastId 的消息（按顺序发送，所以它们都已确认）。</summary>
    public async Task RemoveThroughAsync(long lastId)
    {
        await using var db = await OpenAsync();
        await db.ExecuteAsync("DELETE FROM outbox WHERE id <= @lastId", new { lastId });
    }

    public async Task<long> CountAsync()
    {
        await using var db = await OpenAsync();
        return await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM outbox");
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }
}
