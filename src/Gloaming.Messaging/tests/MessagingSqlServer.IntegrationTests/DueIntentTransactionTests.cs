using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The transactions that due intents accept, and a token that is cancelled while a statement waits.
public sealed class DueIntentTransactionTests(SqlServerFixture sqlServer)
    : DueIntentSuite<BillingStore>
{
    [Theory]
    [InlineData(IsolationLevel.ReadUncommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task DueIntentOperations_OutsideReadCommitted_AreRejectedExceptStaging(
        IsolationLevel isolation
    )
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
        var key = Occurrence();
        await using var session = await harness.Server.OpenAsync();
        await using var transaction = await session.BeginTransactionAsync(isolation, Token);

        await harness.DueIntents().StageAsync(transaction, key, Due, Message(), Token);
        foreach (var operation in Operations(harness, key).Skip(1))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                operation(transaction, Token)
            );
        await transaction.CommitAsync(Token);

        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
    }

    // Another session holds the whole table.
    [Fact]
    public async Task DueIntentOperation_CancelledWhileItWaits_ReportsTheCallersCancellation()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        var key = Occurrence();
        await StageAsync(harness, key, Due);
        await using var holder = await harness.Storage.BeginAsync();
        await harness.ExecuteAsync(
            $"ALTER TABLE {harness.DueIntentTable} SET (LOCK_ESCALATION = TABLE)",
            holder
        );

        foreach (var operation in Operations(harness, key))
        {
            await using var transaction = await harness.Storage.BeginAsync();
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var waiting = operation(transaction.Transaction, caller.Token);
            await harness.WaitUntilBlockedAsync(transaction);

            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CancelledWait.CancelAsync(waiting, caller)
            );
            Assert.Equal(caller.Token, cancelled.CancellationToken);
        }

        await holder.RollbackAsync();
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(0L, await OutboxAsync(harness));
    }

    // Staging first.
    private static IEnumerable<Func<DbTransaction, CancellationToken, Task>> Operations(
        SqlServerScheduling.Harness<BillingStore> harness,
        DueIntentKey key
    )
    {
        var intents = harness.DueIntents();
        return
        [
            (transaction, token) =>
                intents.StageAsync(transaction, Occurrence(), Due, Message(), token),
            (transaction, token) => intents.SuppressAsync(transaction, key, token),
            (transaction, token) =>
                intents.SuppressPendingAsync(transaction, Scope, key.ScheduleId, 1, token),
            (transaction, token) => intents.ReleaseAsync(transaction, Scope, Due, 1, token),
            (transaction, token) =>
                harness.DeleteClosedAsync(transaction, Scope, Due.AddYears(100), 1, token),
        ];
    }
}
