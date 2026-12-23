using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Competing writers with READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database: a
// plain read takes shared locks and waits for another transaction's uncommitted write.
//
// Only these proofs run in this mode: they cover every case in which an operation runs beside
// another transaction's uncommitted write. The cost: a plain read added later to a path that only
// one-session proofs cover is not tried with the snapshot off. EF is not run in this mode either.
// A context opens the connection and begins and ends the transaction, and the same stores send the
// same statements on it; EfContextCompetingWriterTests proves that path with the snapshot on.
public sealed class SqlClientLockingReadTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour<SqlClientStorageTests.Billing>
{
    protected override async Task<
        ServerStorageHarness<SqlClientStorageTests.Billing>
    > HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<SqlClientStorageTests.Billing>(
            sqlServer,
            readCommittedSnapshot: false,
            Token
        );
}
