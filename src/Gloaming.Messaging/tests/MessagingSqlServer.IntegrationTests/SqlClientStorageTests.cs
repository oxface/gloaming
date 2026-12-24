using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The storage behaviour suite on SQL Server through plain SqlClient, as a consumer without EF (or
// with Dapper, which adds only extension methods on the same connection) calls it: the caller
// opens each connection, begins and ends each transaction and creates the tables from the
// package's DDL. Nothing is registered and no DbContext exists. SqlClientCompetingWriterTests runs
// the rest of the suite this way.
//
// READ_COMMITTED_SNAPSHOT is on. With it off a plain read waits for another transaction's
// uncommitted write. No proof here meets one, so these do not run again in that mode; the
// competing-writer proofs do (SqlClientLockingReadTests). The cost: a plain read added later to a
// path that only these proofs cover is not tried with the snapshot off.
public sealed class SqlClientStorageTests(SqlServerFixture sqlServer)
    : ServerStorageBehaviour<SqlClientStorageTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected override async Task<StorageHarness<Billing>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<Billing>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}
