using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Beside the shared cases, what only PostgreSQL has: constraints and indexes that exist without
// being in force, and a unique constraint that can be deferred.
public sealed class ConstraintAndIndexVerificationTests(PostgreSqlFixture postgres)
    : ConstraintAndIndexVerificationBehaviour
{
    private static readonly StorageTable Outbox = new("public", "outbox");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await PostgresTableVerificationHarness.CreateAsync(postgres);

    // The contributions reference the sets they were verified with, not another application's.
    [Fact]
    public async Task ContributionForeignKey_ToAnotherSetsTable_FailsVerificationByTheTableItNeeds()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var sets = new StorageTable("public", "sets");
        var contributions = new StorageTable("public", "contributions");
        await harness.ExecuteAsync(
            PostgresMessagingSchema.CreateContributionTablesSql(
                new("public", "other_sets"),
                contributions
            )
                + PostgresMessagingSchema.CreateContributionTablesSql(
                    sets,
                    new("public", "other_contributions")
                )
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyContributionTablesAsync(
                harness.Connection,
                sets,
                contributions,
                Token
            )
        );

        string difference = Assert.Single(failure.Message.Split('\n')[1..]);
        Assert.Contains("foreign key", difference, StringComparison.Ordinal);
        Assert.Contains("sets", difference, StringComparison.Ordinal);
    }

    // What CREATE INDEX CONCURRENTLY leaves behind when it fails.
    [Fact]
    public async Task ClaimIndex_LeftInvalid_FailsVerificationByItsColumns()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await harness.ExecuteAsync(
            "UPDATE pg_index SET indisvalid = false WHERE indrelid = 'outbox'::regclass AND pg_get_indexdef(indexrelid) LIKE '%(available_at,%'"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );

        string difference = Assert.Single(failure.Message.Split('\n')[1..]);
        Assert.Contains("available_at", difference, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NOT VALID", "VALIDATE CONSTRAINT")]
    [InlineData("NOT ENFORCED", "ENFORCED")]
    public async Task Check_NotInForce_FailsVerificationByItsColumnUntilItIs(
        string option,
        string remedy
    )
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
                + $"""
                ALTER TABLE outbox DROP CONSTRAINT ck_outbox_schema;
                ALTER TABLE outbox ADD CONSTRAINT own CHECK (schema_version > 0) {option};
                """
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );
        string difference = Assert.Single(failure.Message.Split('\n')[1..]);
        Assert.Contains("schema_version", difference, StringComparison.Ordinal);
        Assert.Contains(remedy, difference, StringComparison.Ordinal);

        await harness.ExecuteAsync(
            """
            ALTER TABLE outbox DROP CONSTRAINT own;
            ALTER TABLE outbox ADD CONSTRAINT other CHECK (schema_version > 0);
            """
        );
        await PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
    }

    // A unique constraint enforces what the DDL text's unique index does. A deferrable one can't
    // decide ON CONFLICT.
    [Theory]
    [InlineData("", 0)]
    [InlineData("DEFERRABLE", 1)]
    public async Task UniqueConstraint_InPlaceOfTheUniqueIndex_PassesVerificationUnlessDeferrable(
        string option,
        int differences
    )
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var ddl = harness.Texts.Single(text => text.Role == "due intents");
        StorageTable[] tables = [new("public", "due")];

        var found = await harness.DifferencesAsync(
            ddl,
            tables,
            ddl.Create(tables)
                .Replace(
                    "CREATE UNIQUE INDEX ON \"public\".\"due\" (message_id);",
                    $"ALTER TABLE due ADD UNIQUE (message_id) {option};",
                    StringComparison.Ordinal
                )
        );

        Assert.Equal(differences, found.Length);
        Assert.All(found, difference =>
            Assert.Contains("message_id", difference, StringComparison.Ordinal)
        );
    }
}
