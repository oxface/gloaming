using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The shared transaction cases through plain SqlClient, and what this driver does with a committed
// transaction.
public sealed class SqlClientTransactionTests(SqlServerFixture sqlServer)
    : ServerTransactionBehaviour<BillingStore>
{
    // The driver clears the connection of a committed transaction, so the operation refuses it by
    // name. Npgsql keeps that connection and refuses the transaction itself.
    [Fact]
    public async Task StorageOperations_AfterTheirTransactionEnded_AreRefusedByName()
    {
        await using var harness = await HarnessAsync();
        await using var ended = await harness.BeginAsync();
        await ended.CommitAsync();

        await AssertRefusedByNameAsync(harness, ended.Transaction);
    }

    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}
