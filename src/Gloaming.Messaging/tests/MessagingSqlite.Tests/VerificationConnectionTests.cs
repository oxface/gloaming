using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// Beside the shared cases, what only SQLite has: read-only files and attached databases.
public sealed class VerificationConnectionTests : VerificationConnectionBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqliteTableVerificationHarness.CreateAsync();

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
