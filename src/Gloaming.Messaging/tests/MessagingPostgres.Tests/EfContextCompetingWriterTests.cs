using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Competing writers through an EF context, the way EfContextStorageTests runs one session at a time.
public sealed class EfContextCompetingWriterTests(PostgreSqlFixture postgres)
    : CompetingWriterBehaviour<EfContextStorageTests.BillingContext>
{
    protected override async Task<
        ServerStorageHarness<EfContextStorageTests.BillingContext>
    > HarnessAsync() => await EfContextHarness.CreateAsync(postgres);
}
