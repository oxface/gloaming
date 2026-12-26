using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.Sqlite.Tests;

// Beside the shared cases, names outside ASCII, which SQLite does not fold.
public sealed class ColumnVerificationTests : ColumnVerificationBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqliteTableVerificationHarness.CreateAsync();

    // SQLite folds only ASCII letters, so these two names are different columns.
    [Fact]
    public async Task OwnColumns_NamedOutsideAscii_PassVerificationWithTheirDefaults()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var table = new StorageTable("main", "outbox");
        await harness.ExecuteAsync(
            SqliteMessagingSchema.CreateOutboxTableSql(table)
                + """
                ALTER TABLE outbox ADD COLUMN "Ünit" TEXT NOT NULL DEFAULT 'x';
                ALTER TABLE outbox ADD COLUMN "ünit" TEXT NOT NULL DEFAULT 'y';
                """
        );

        await SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, table, Token);
    }
}
