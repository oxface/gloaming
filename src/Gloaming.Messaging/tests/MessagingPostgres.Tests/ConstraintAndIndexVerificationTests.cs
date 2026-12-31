using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Beside the shared cases, a unique constraint that can be deferred, which only PostgreSQL has.
public sealed class ConstraintAndIndexVerificationTests(PostgreSqlFixture postgres)
    : ConstraintAndIndexVerificationBehaviour
{
    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await PostgresTableVerificationHarness.CreateAsync(postgres);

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
