using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The storage behaviour suite on SQL Server through an EF context (EfContextHarness).
// EfContextCompetingWriterTests runs the rest of the suite this way. READ_COMMITTED_SNAPSHOT is on;
// SqlClientLockingReadTests says what runs with it off.
public sealed class EfContextStorageTests(SqlServerFixture sqlServer)
    : ServerStorageBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync() =>
        await EfContextHarness.CreateAsync(sqlServer);
}
