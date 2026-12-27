using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed class SqlClientCancellationTests(SqlServerFixture sqlServer)
    : ServerCancellationBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> ServerHarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );

    protected override string LockTableSql(string table) =>
        $"ALTER TABLE {table} SET (LOCK_ESCALATION = TABLE)";
}
