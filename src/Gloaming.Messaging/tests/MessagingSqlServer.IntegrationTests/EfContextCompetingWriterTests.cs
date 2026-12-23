using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Competing writers through an EF context, the way EfContextStorageTests runs one session at a time.
public sealed class EfContextCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour<EfContextStorageTests.BillingContext>
{
    protected override async Task<
        ServerStorageHarness<EfContextStorageTests.BillingContext>
    > HarnessAsync() => await EfContextHarness.CreateAsync(sqlServer);
}
