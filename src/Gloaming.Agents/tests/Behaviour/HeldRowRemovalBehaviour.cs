using System.Data;
using System.Data.Common;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

// A removal of checkpoints or history snapshots while another transaction holds the rows that it would
// delete. Its query reads past them, so it is the DELETE that waits. ServerStoreCancellationBehaviour
// cancels while the query waits.
public abstract class HeldRowRemovalBehaviour(TestDatabase provider)
    : CheckpointRemovalProof(provider)
{
    // The holder is another removal of the same row.
    [Theory]
    [InlineData("checkpoint", true)]
    [InlineData("checkpoint", false)]
    [InlineData("history", true)]
    [InlineData("history", false)]
    public async Task Removal_OfARowThatAnotherTransactionHolds_WaitsAndDeletesItIfItIsStillThere(
        string record,
        bool holderCommits
    )
    {
        var connection = await TwoRowsAsync(record);
        await using var holder = Open(connection);
        await using var holding = await holder.Database.BeginTransactionAsync(Token);
        Assert.Equal(1, await RemoveAsync(holder, record));
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        var removal = RemoveAsync(database, record);
        await Provider.WaitForBlockedSessionAsync(connection, Token);
        Assert.False(removal.IsCompleted);
        if (holderCommits)
            await holding.CommitAsync(Token);
        else
            await holding.RollbackAsync(Token);

        Assert.Equal(holderCommits ? 0 : 1, await removal);
        await transaction.CommitAsync(Token);
        Assert.Equal(1, await CountAsync(database, record));
    }

    [Theory]
    [InlineData("checkpoint")]
    [InlineData("history")]
    public async Task Removal_ThatWaitsLongerThanTheCommandTimeout_FailsAndCanBeRunAgain(
        string record
    )
    {
        var connection = await TwoRowsAsync(record);
        await using var holder = Open(connection);
        await using (await holder.Database.BeginTransactionAsync(Token))
        {
            Assert.Equal(1, await RemoveAsync(holder, record));
            await using var waiter = Open(connection);
            waiter.Database.SetCommandTimeout(1);
            await using var transaction = await waiter.Database.BeginTransactionAsync(Token);

            var failed = await Assert.ThrowsAnyAsync<Exception>(() => RemoveAsync(waiter, record));

            Assert.IsNotType<OperationCanceledException>(failed, exactMatch: false);
            Assert.True(failed is DbException || failed.InnerException is DbException);
            await transaction.RollbackAsync(Token);
        }

        await using var database = Open(connection);
        Assert.Equal(2, await CountAsync(database, record));
        await using var again = await database.Database.BeginTransactionAsync(Token);
        Assert.Equal(1, await RemoveAsync(database, record));
    }

    [Theory]
    [InlineData("checkpoint")]
    [InlineData("history")]
    public async Task Removal_CancelledWhileItsDeleteWaits_ThrowsTheCallersCancellation(
        string record
    )
    {
        var connection = await TwoRowsAsync(record);
        await using var holder = Open(connection);
        await using var holding = await holder.Database.BeginTransactionAsync(Token);
        Assert.Equal(1, await RemoveAsync(holder, record));
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = RemoveAsync(database, record, caller.Token);
        await Provider.WaitForBlockedSessionAsync(connection, Token);
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        await transaction.RollbackAsync(Token);
        await holding.RollbackAsync(Token);
        Assert.Equal(2, await CountAsync(database, record));
    }

    // It could count a row that rolls back later among the newest, and delete the last committed one.
    [Theory]
    [InlineData("checkpoint")]
    [InlineData("history")]
    public async Task Removal_ThatWouldReadUncommittedRows_IsRefusedAndDeletesNothing(string record)
    {
        var connection = await TwoRowsAsync(record);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadUncommitted,
            Token
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() => RemoveAsync(database, record));

        Assert.Equal(2, await CountAsync(database, record));
    }

    private async Task<string> TwoRowsAsync(string record)
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        for (int i = 1; i <= 2; i++)
            if (record == "checkpoint")
                await WriteAsync(database, $"{i}", i);
            else
                database.Add(
                    new AgentHistorySnapshot
                    {
                        PartitionKey = "demo",
                        ConversationKey = "document",
                        AgentKey = "editor",
                        SessionKey = "session",
                        Id = $"{i}",
                        Messages = "[]",
                        RecordedAt = Minute(i),
                    }
                );

        await database.SaveChangesAsync(Token);
        return connection;
    }

    private static Task<int> RemoveAsync(
        DemoContext database,
        string record,
        CancellationToken? cancellationToken = null
    ) =>
        record == "checkpoint"
            ? RemoveAsync(database, before: 50, cancellationToken: cancellationToken)
            : AgentHistoryRetention.DeleteBatchAsync(
                database,
                "demo",
                "document",
                [],
                1,
                Minute(50),
                1000,
                cancellationToken ?? Token
            );
}
