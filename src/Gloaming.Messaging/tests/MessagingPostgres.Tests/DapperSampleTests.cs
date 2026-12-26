using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Samples.Messaging.Dapper;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// The second run through the Dapper sample's own code (DapperSampleHarness). What it is there for: the
// sample's migration creates the tables, and its InvoiceIssuer and OrderPlacedHandler make the business
// writes. The caller opens the connections and begins, commits or rolls back the transactions with
// Npgsql, as the sample's caller would and as the plain run does, so only the cases about what the
// caller brings run again.
public sealed class DapperSampleTests(PostgreSqlFixture postgres) : CallerBehaviour<DapperModule>
{
    // The migration holds a copy of the package's DDL text.
    [Fact]
    public async Task SampleMigration_WithItsCopiedDdl_CreatesTablesThatPassVerification()
    {
        await using var harness = await HarnessAsync();

        await PostgresMessagingSchema.VerifyOutboxTableAsync(
            harness.Reads,
            Billing.OutboxTable,
            Token
        );
        await PostgresMessagingSchema.VerifyInboxTableAsync(
            harness.Reads,
            Billing.InboxTable,
            Token
        );
    }

    protected override async Task<StorageHarness<DapperModule>> HarnessAsync() =>
        await DapperSampleHarness.CreateAsync(postgres);
}
