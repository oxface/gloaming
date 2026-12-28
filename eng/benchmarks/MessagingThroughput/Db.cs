using System.Data.Common;
using System.Globalization;
using Gloaming.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MessagingThroughput;

internal abstract class Db
{
    public const string Route = "orders";
    public const string Subscription = "billing.orders";
    public const string Producer = "orders";
    public static readonly StorageTable Outbox = new("bench", "outbox");
    public static readonly StorageTable Inbox = new("bench", "inbox");

    public string Name = "";
    public string Database = "";

    public abstract DbConnection Create();

    public async Task<DbConnection> OpenAsync(CancellationToken token = default)
    {
        var connection = Create();
        await connection.OpenAsync(token);
        return connection;
    }

    public abstract DbConnection Admin();
    public abstract void ClearPools();
    public abstract Task CreateAsync(string database);
    public abstract Task DropAsync(string database);

    // Keeps the current database's files as a template and restores them under another name.
    public abstract Task SaveTemplateAsync(string template);
    public abstract Task CloneAsync(string template, string database);
    public abstract Task<bool> HasTemplateAsync(string template);
    public abstract Task FillOutboxAsync(int pending);
    public abstract Task FillFinishedAsync(int rows);
    public abstract Task FillInboxAsync(int pending);
    public abstract Task SettleAsync();
    public abstract Task<Counters> CountersAsync();
    public abstract Task<Dictionary<string, object>> SizesAsync(string table);
    public abstract IOutbox<Store> NewOutbox();
    public abstract IInbox<Store> NewInbox();
    public abstract void AddDispatcher<TStore, TPublisher>(IServiceCollection services)
        where TPublisher : class, IMessagePublisher;
    public abstract void AddInboxProcessor(IServiceCollection services);
    public abstract void AddEf(IServiceCollection services);
    public abstract Task<int> RetainAsync(
        DbTransaction tx,
        DateTimeOffset before,
        int batch,
        CancellationToken token
    );
    public abstract string BatchClaim(int batch);
    public abstract string BatchComplete { get; }
    public abstract void BatchClaimParameters(DbCommand command, Guid token);
    public abstract void BatchCompleteParameters(DbCommand command, Guid token, List<Guid> ids);

    public async Task ExecAsync(string sql, int timeout = 1800)
    {
        await using var connection = await OpenAsync();
        await ExecAsync(connection, sql, timeout);
    }

    public static async Task ExecAsync(DbConnection connection, string sql, int timeout = 1800)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = timeout;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<object?[]>> RowsAsync(string sql)
    {
        await using var connection = await OpenAsync();
        return await RowsAsync(connection, sql);
    }

    public static async Task<List<object?[]>> RowsAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 1800;
        await using var reader = await command.ExecuteReaderAsync();
        List<object?[]> rows = [];
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (int i = 0; i < row.Length; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }

        return rows;
    }

    public async Task<long> ScalarAsync(string sql) =>
        Convert.ToInt64((await RowsAsync(sql))[0][0], CultureInfo.InvariantCulture);
}
