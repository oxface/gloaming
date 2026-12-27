using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Beside the shared cases, a unique constraint that can be deferred, which only PostgreSQL has, and
// whose table a foreign key references.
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

    // It can't decide ON CONFLICT, as the unique index does.
    [Fact]
    public async Task DeferrableUniqueConstraint_InPlaceOfTheUniqueIndex_FailsVerificationByItsColumn()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        var ddl = harness.Texts.Single(text => text.Role == harness.UniqueRole);
        var tables = harness.NewTables(ddl);

        string difference = Assert.Single(
            await harness.DifferencesAsync(
                ddl,
                tables,
                harness
                    .WithOtherUniqueForm(ddl.Create(tables))
                    .Replace(
                        "ADD UNIQUE (message_id)",
                        "ADD UNIQUE (message_id) DEFERRABLE",
                        StringComparison.Ordinal
                    )
            )
        );

        Assert.Contains("message_id", difference, StringComparison.Ordinal);
    }
}
