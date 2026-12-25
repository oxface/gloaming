using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed class SqlClientCancellationTests(SqlServerFixture sqlServer)
    : ServerCancellationBehaviour<SqlClientStorageTests.Billing>
{
    // SqlClient itself throws a cancellation without the caller's token here.
    [Theory]
    [MemberData(nameof(CancelledOperations.All), MemberType = typeof(CancelledOperations))]
    public async Task Operation_WithACancelledToken_ThrowsTheCallersCancellation(string operation)
    {
        await using var harness = await HarnessAsync();
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(harness, operation, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    protected override async Task<
        ServerStorageHarness<SqlClientStorageTests.Billing>
    > ServerHarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<SqlClientStorageTests.Billing>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );

    protected override string LockTableSql(string table) =>
        $"ALTER TABLE {table} SET (LOCK_ESCALATION = TABLE)";
}
