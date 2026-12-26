using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// Beside the shared cases, what only SQLite has: one write lock per database, read-only files and
// attached databases.
public sealed class VerificationConnectionTests : VerificationConnectionBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqliteTableVerificationHarness.CreateAsync();

    // The verification waits for no writer and holds none up: the other connection has the write
    // lock before, during and after it.
    [Fact]
    public async Task OpenWriter_OnAnotherConnection_DoesNotBlockTheVerification()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var table = new StorageTable("main", "outbox");
        await harness.ExecuteAsync(
            "PRAGMA journal_mode = WAL;" + SqliteMessagingSchema.CreateOutboxTableSql(table)
        );
        await using var writer = new SqliteConnection(harness.ConnectionString);
        await writer.OpenAsync(Token);
        await using var transaction = writer.BeginTransaction();
        await using var write = writer.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = "CREATE TABLE written (id INTEGER)";
        await write.ExecuteNonQueryAsync(Token);

        ((SqliteConnection)harness.Connection).DefaultTimeout = 1;
        await SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, table, Token);

        await transaction.CommitAsync(Token);
    }

    [Fact]
    public async Task ReadOnlyFile_WithAMatchingTable_PassesVerification()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var table = new StorageTable("main", "outbox");
        await harness.ExecuteAsync(SqliteMessagingSchema.CreateOutboxTableSql(table));
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder(harness.ConnectionString)
            {
                Mode = SqliteOpenMode.ReadOnly,
            }.ConnectionString
        );
        await connection.OpenAsync(Token);

        await SqliteMessagingSchema.VerifyOutboxTableAsync(connection, table, Token);
    }

    // A schema is a database on the connection, and its table is the one that is compared.
    [Fact]
    public async Task AttachedDatabase_NamedAsTheSchema_IsTheOneVerified()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var attached = new StorageTable("side", "outbox");
        await harness.ExecuteAsync("ATTACH DATABASE ':memory:' AS side");
        await harness.ExecuteAsync(
            SqliteMessagingSchema.CreateOutboxTableSql(new StorageTable("main", "outbox"))
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, attached, Token)
        );
        Assert.Contains(
            "side.outbox",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
        await harness.ExecuteAsync(SqliteMessagingSchema.CreateOutboxTableSql(attached));
        await SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, attached, Token);
    }
}
