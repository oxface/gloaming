using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Beside the shared cases, the storage parameters that only PostgreSQL has.
public sealed class TableShapeVerificationTests(PostgreSqlFixture postgres)
    : TableShapeVerificationBehaviour
{
    private static readonly StorageTable Outbox = new("public", "outbox");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await PostgresTableVerificationHarness.CreateAsync(postgres);

    // A queue table that is updated often is a usual reason to tune them.
    [Fact]
    public async Task StorageParameters_TunedOnTheTableAndItsIndex_PassVerification()
    {
        await using var harness = await PostgresTableVerificationHarness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            PostgresMessagingSchema
                .CreateOutboxTableSql(Outbox)
                .Replace(
                    "(available_at, queued_at, message_id)",
                    "(available_at, queued_at, message_id) WITH (fillfactor = 70, deduplicate_items = off)",
                    StringComparison.Ordinal
                ) + "ALTER TABLE outbox SET (fillfactor = 70);"
        );

        await PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
    }
}
