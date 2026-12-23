using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// The storage behaviour suite on PostgreSQL through an EF context (EfContextHarness).
// EfContextCompetingWriterTests runs the rest of the suite this way, and the plain-Npgsql path runs
// the same suite in MessagingPostgres.Tests.
public sealed class EfContextStorageTests(PostgreSqlFixture postgres)
    : ServerStorageBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync() =>
        await EfContextHarness.CreateAsync(postgres);
}
