using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Competing writers through plain SqlClient with READ_COMMITTED_SNAPSHOT on: a plain read beside an
// open write returns the last committed row.
public sealed class SqlClientCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour<SqlClientStorageTests.Billing>
{
    protected override async Task<
        ServerStorageHarness<SqlClientStorageTests.Billing>
    > HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<SqlClientStorageTests.Billing>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}
