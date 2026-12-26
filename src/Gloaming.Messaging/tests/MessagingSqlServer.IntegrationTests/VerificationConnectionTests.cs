using Gloaming.Messaging.StorageBehaviour;
using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Beside the shared cases, definitions hidden from a login, implicit transactions and a migration
// that is still running.
public sealed class VerificationConnectionTests(SqlServerFixture sqlServer)
    : VerificationConnectionBehaviour
{
    private static readonly StorageTable Outbox = new("dbo", "outbox");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqlServerTableVerificationHarness.CreateAsync(sqlServer);

    // The verification of each text, before it uses the connection, which nobody opened.
    [Fact]
    public async Task TableName_OverTheIdentifierLimit_IsRejectedBeforeUsingTheConnection()
    {
        await using var connection = new SqlConnection();
        var tooLong = new StorageTable("billing", new string('t', 129));
        foreach (var ddl in SqlServerTableVerificationHarness.Ddl)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                ddl.Verify(connection, [tooLong, new("billing", "other")], Token)
            );
    }

    // Without the right, SQL Server returns the rows and hides their text. Neither "no difference"
    // nor "every check is missing" would be true.
    [Fact]
    public async Task RuntimeLogin_WithoutViewDefinition_IsRejectedByItsNameUntilItIsGranted()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(SqlServerMessagingSchema.CreateOutboxTableSql(Outbox));
        await using var runtime = await harness.RuntimeUserAsync("SELECT, INSERT, UPDATE");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerMessagingSchema.VerifyOutboxTableAsync(runtime.Connection, Outbox, Token)
        );
        Assert.Contains("VIEW DEFINITION", failure.Message, StringComparison.Ordinal);

        await harness.ExecuteAsync($"GRANT VIEW DEFINITION ON dbo.outbox TO [{runtime.Name}]");
        await SqlServerMessagingSchema.VerifyOutboxTableAsync(runtime.Connection, Outbox, Token);
    }

    // SQL Server doesn't tell this login that the table exists.
    [Fact]
    public async Task RuntimeLogin_WithoutAnyRightOnTheTable_FailsVerificationByTheTablesName()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(SqlServerMessagingSchema.CreateOutboxTableSql(Outbox));
        await using var runtime = await harness.RuntimeUserAsync(null);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerMessagingSchema.VerifyOutboxTableAsync(runtime.Connection, Outbox, Token)
        );

        Assert.Contains(
            "dbo.outbox",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    // A session setting that opens a transaction with the first statement that reads a table. The
    // verification opens none for itself, and ends none that the caller's own statement opened.
    [Fact]
    public async Task ImplicitTransactions_OnTheConnection_KeepTheCallersWorkAndAreLeftWithoutATransaction()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(
            SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
                + "\nCREATE TABLE orders (id int NOT NULL);"
        );
        await harness.ExecuteAsync("SET IMPLICIT_TRANSACTIONS ON");

        await SqlServerMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
        Assert.Equal(0, await harness.CountAsync("SELECT @@TRANCOUNT"));

        await harness.ExecuteAsync("INSERT INTO orders VALUES (1), (2), (3)");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );
        await harness.ExecuteAsync("COMMIT; SET IMPLICIT_TRANSACTIONS OFF");
        Assert.Equal(3, await harness.CountAsync("SELECT count(*) FROM orders"));
    }

    // Every Gloaming table on SQL Server has checks and defaults, whose text would be hidden too.
    [Fact]
    public async Task RuntimeLogin_WithoutViewDefinitionOnAnIndexFilter_IsRejectedByItsName()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(FilteredSql("dbo.filtered"));
        await using var runtime = await harness.RuntimeUserAsync("SELECT, INSERT, UPDATE");
        var verification = new SqlServerTableVerification(
            "sample",
            "dbo",
            "filtered",
            FilteredSql("#expected"),
            "#expected"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            verification.FindDifferencesAsync(runtime.Connection, Token)
        );
        Assert.Contains("VIEW DEFINITION", failure.Message, StringComparison.Ordinal);
        Assert.Empty(await verification.FindDifferencesAsync(harness.Connection, Token));

        static string FilteredSql(string table) => $"""
            CREATE TABLE {table} (id int NOT NULL, note nvarchar(10) NULL);
            CREATE INDEX noted ON {table} (id) WHERE note IS NOT NULL;
            """;
    }

    // A migration that is still running on another table. The database is small, so SQL Server
    // prefers to scan its catalog, and a scan waits for every uncommitted row.
    [Fact]
    public async Task UncommittedMigration_OfAnotherTable_DoesNotBlockTheVerification()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        foreach (var ddl in harness.Texts)
            await harness.ExecuteAsync(ddl.Create([new("dbo", ddl.Role)]));
        await harness.ExecuteAsync("CREATE TABLE dbo.changed (id int NOT NULL, note int NULL)");
        await using var other = await harness.OpenAsync();
        await using var transaction = await other.BeginTransactionAsync(Token);
        await using var migration = other.CreateCommand();
        migration.Transaction = transaction;
        migration.CommandText = """
            CREATE TABLE dbo.added (id int NOT NULL PRIMARY KEY CHECK (id > 0), note int NULL DEFAULT 1);
            CREATE INDEX noted ON dbo.added (note) WHERE note IS NOT NULL;
            ALTER TABLE dbo.changed ADD region int NOT NULL DEFAULT 1 CHECK (region > 0);
            CREATE INDEX regions ON dbo.changed (region) WHERE note IS NOT NULL;
            """;
        await migration.ExecuteNonQueryAsync(Token);

        await harness.ExecuteAsync("SET LOCK_TIMEOUT 2000");
        foreach (var ddl in harness.Texts)
            await ddl.Verify(harness.Connection, [new("dbo", ddl.Role)], Token);

        await transaction.CommitAsync(Token);
    }
}
