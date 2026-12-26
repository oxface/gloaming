using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// Beside the shared cases, the rights of a runtime login and the settings of a session.
public sealed class VerificationConnectionTests(PostgreSqlFixture postgres)
    : VerificationConnectionBehaviour
{
    private static readonly StorageTable Outbox = new("public", "outbox");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await PostgresTableVerificationHarness.CreateAsync(postgres);

    // The verification of each text, before it uses the connection, which nobody opened.
    [Fact]
    public async Task TableName_OverTheIdentifierLimit_IsRejectedBeforeUsingTheConnection()
    {
        await using var connection = new NpgsqlConnection();
        var tooLong = new StorageTable("billing", new string('t', 64));
        foreach (var ddl in PostgresTableVerificationHarness.Ddl)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                ddl.Verify(connection, [tooLong, new("billing", "other")], Token)
            );
    }

    // An application's own login: it may read and write the table and create nothing in a schema.
    [Fact]
    public async Task RuntimeLogin_WithoutCreateOnAnySchema_PassesVerification()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await using var runtime = await harness.RuntimeLoginAsync("SELECT, INSERT, UPDATE");

        await PostgresMessagingSchema.VerifyOutboxTableAsync(runtime, Outbox, Token);

        var refused = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var create = new NpgsqlCommand("CREATE TABLE own (id int)", runtime);
            await create.ExecuteNonQueryAsync(Token);
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }

    // The catalog is readable to every login, so no right on the table itself is needed.
    [Fact]
    public async Task RuntimeLogin_WithoutAnyRightOnTheTable_FailsVerificationOnlyByItsDifference()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
                + "ALTER TABLE outbox DROP CONSTRAINT ck_outbox_schema;"
        );
        await using var runtime = await harness.RuntimeLoginAsync(null);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(runtime, Outbox, Token)
        );

        Assert.Contains(
            "schema_version",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task RuntimeLogin_WithoutTheTemporaryRight_IsRejectedByItsName()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await using var runtime = await harness.RuntimeLoginAsync("SELECT");
        await harness.ExecuteAsync(
            $"REVOKE TEMPORARY ON DATABASE \"{harness.Connection.Database}\" FROM PUBLIC"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(runtime, Outbox, Token)
        );

        Assert.Contains("TEMPORARY", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadOnlyConnection_ForTheVerification_IsRejectedAsReadOnly()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await harness.ExecuteAsync("SET default_transaction_read_only = on");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );

        Assert.Contains("read-only", failure.Message, StringComparison.Ordinal);
    }

    // The settings of the caller's session change how the catalog prints a definition.
    [Fact]
    public async Task CallersSession_WithItsOwnSearchPathAndQuoting_KeepsThemAndPassesVerification()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var sets = new StorageTable("billing", "sets");
        var contributions = new StorageTable("billing", "contributions");
        await harness.ExecuteAsync(
            "CREATE SCHEMA billing;"
                + PostgresMessagingSchema.CreateContributionTablesSql(sets, contributions)
                + "SET search_path = billing; SET quote_all_identifiers = on;"
        );

        await PostgresMessagingSchema.VerifyContributionTablesAsync(
            harness.Connection,
            sets,
            contributions,
            Token
        );

        Assert.Equal(
            1,
            await harness.CountAsync(
                "SELECT count(*) WHERE current_setting('search_path') = 'billing' AND current_setting('quote_all_identifiers') = 'on'"
            )
        );
    }
}
