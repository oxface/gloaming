using System.Data.Common;
using Gloaming.CommandReceipts.TestSupport;
using Microsoft.Data.Sqlite;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// Deferred is the hardest case: the store must take the write lock itself.
public sealed class SqliteReceiptBehaviour() : ReceiptBehaviour(new SqliteHarness(deferred: true));

// The default IMMEDIATE transaction holds the write lock from BEGIN, as EF begins it.
public sealed class SqliteImmediateReceiptBehaviour()
    : ReceiptBehaviour(new SqliteHarness(deferred: false));

// No container: each test gets a new database file in WAL mode, which the consumer sets.
internal sealed class SqliteHarness(bool deferred) : ReceiptHarness
{
    internal static readonly SqliteCommandReceipts Store = new("main", "receipt\"results");

    private string path = "";

    public override string ReceiptTable => "\"main\".\"receipt\"\"results\"";

    public string ConnectionString(int? timeoutSeconds = null)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        if (timeoutSeconds is { } timeout)
            builder.DefaultTimeout = timeout;
        return builder.ConnectionString;
    }

    public override async Task CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        path = Path.Combine(Path.GetTempPath(), $"gloaming-receipts-{Guid.NewGuid():N}.db");
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            PRAGMA journal_mode = WAL;
            {Store.CreateTableSql()}
            CREATE TABLE effects (id TEXT PRIMARY KEY) STRICT;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public override async Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        return ((SqliteConnection)connection).BeginTransaction(deferred);
    }

    public override CommandReceiptStore Receipts => Store;

    public override CommandReceiptStore BudgetedReceipts(int maxTextBytes) =>
        new SqliteCommandReceipts("main", "receipt\"results", maxTextBytes);

    // SQLite exposes no lock waits; a blocked writer stays blocked, so a short wait shows it.
    public override Task WaitForLockWaiterAsync(CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);

    public override ValueTask DisposeAsync()
    {
        foreach (string file in new[] { path, path + "-wal", path + "-shm" })
            File.Delete(file);

        return ValueTask.CompletedTask;
    }
}
