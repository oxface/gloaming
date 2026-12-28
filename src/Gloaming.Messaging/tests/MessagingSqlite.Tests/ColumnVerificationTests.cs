using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// Beside the shared cases, names in other case, which SQLite folds within ASCII only.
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

    // The last letter is the Kelvin sign, whose lower case is an ASCII k in .NET and not in SQLite.
    // The verification has to give the same answer as the store's own statement.
    [Theory]
    [InlineData("tenant_key", "Tenant_KEY", true)]
    [InlineData("tenant_key", "tenant_\u212Aey", false)]
    public async Task Column_SpelledInOtherCase_PassesVerificationOnlyIfTheStoreFindsIt(
        string name,
        string spelled,
        bool found
    )
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var ddl = harness.Texts.Single(text => text.Role == "outbox");
        var table = new StorageTable("main", "outbox");

        string[] differences = await harness.DifferencesAsync(
            ddl,
            [table],
            new DdlText(ddl.Create([table])).Rename(name, spelled)
        );

        await using var transaction = await harness.Connection.BeginTransactionAsync(Token);
        var failure = await Record.ExceptionAsync(() =>
            new SqliteOutbox<BillingStore>(table).EnqueueAsync(
                transaction,
                new(
                    Guid.NewGuid(),
                    "billing",
                    "invoiced",
                    1,
                    JsonSerializer.SerializeToElement(new { })
                ),
                Token
            )
        );
        Assert.Equal(found, failure is null);
        Assert.Equal(found, differences.Length == 0);
        if (!found)
        {
            Assert.IsType<SqliteException>(failure);
            AssertNamed(differences, $"column {name} ");
        }
    }

    // A check, a key and an index name it in the text's own case.
    [Fact]
    public async Task AnyColumn_InOtherCaseThroughoutTheText_PassesVerification()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        foreach (var ddl in harness.Texts)
        {
            var tables = harness.NewTables(ddl);
            string sql = new DdlText(ddl.Create(tables)).Respelled(DdlText.InTitleCase);

            Assert.Empty(await harness.DifferencesAsync(ddl, tables, sql));
        }
    }
}
