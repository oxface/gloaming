using System.Data.Common;
using System.Diagnostics;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The two commands of a batch: how the IDs travel, how the answer is found, and what a completion
// keeps locked while it waits. Triggers are in OutboxClaimTriggerTests, plans and the locks of a claim
// in BatchLockingTests.
public sealed class BatchCommandTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    private const string Table = "billing.[outbox]]messages]";

    // SQL Server stores the first three groups of an ID in another byte order than their text, so the
    // IDs of the batch differ in every byte. A newer feature in a command fails at the older levels.
    [Fact]
    public async Task Batch_AtEachCompatibilityLevel_CompletesExactlyTheMessagesItStillHolds()
    {
        Guid[] ids =
        [
            new("00010203-0405-0607-0809-0a0b0c0d0e0f"),
            new("10111213-1415-1617-1819-1a1b1c1d1e1f"),
            new("f0e1d2c3-b4a5-9687-7869-5a4b3c2d1e0f"),
        ];
        foreach (int level in new[] { 100, 120, 130, 160 })
        {
            await ExecuteAsync($"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level}");
            await ExecuteAsync($"DELETE FROM {Table}");
            foreach (var id in ids)
                await EnqueueAsync(new(id, Route, Route, 1, Message().Payload));
            var publisher = new RecordingPublisher
            {
                // As a successor's claim does after the lease has expired.
                OnPublish = async (message, _) =>
                {
                    if (message.MessageId == ids[1])
                        await Harness.SetAsync(
                            Harness.OutboxTable,
                            message.MessageId,
                            "lease_token = NEWID()"
                        );
                },
            };

            var result = await Harness
                .Dispatcher(publisher)
                .DispatchBatchAsync(await Harness.OpenAsync(), 10, Token);

            Assert.True(new OutboxBatchResult(2, 0, 1) == result, $"{level}: {result}");
            Assert.Equal(ids, publisher.Messages.Select(message => message.MessageId).Order());
            Assert.Equal(
                1,
                await CountAsync(Table, $"message_id = '{ids[1]}' AND dispatched_at IS NULL")
            );
            Assert.Equal(2, await CountAsync(Table, "dispatched_at IS NOT NULL"));
        }
    }

    // A command's answer is its last result set, by the name of the first column. Nothing else may be
    // taken for it, so the test takes the name away as the driver sends each command.
    [Fact]
    public async Task Answer_WithoutTheNameOfItsFirstColumn_RollsTheCommandBack()
    {
        await EnqueueAsync(Message());
        await EnqueueAsync(Message());
        var publisher = new RecordingPublisher();
        var dispatcher = Harness.Dispatcher(publisher);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DispatchWithoutNameAsync("@claimed")
        );
        Assert.Empty(publisher.Messages);
        Assert.Equal(2, await CountAsync(Table, "lease_token IS NULL AND attempts = 0"));

        var failure = await Assert.ThrowsAsync<OutboxBatchNotConfirmedException>(() =>
            DispatchWithoutNameAsync("@completed")
        );
        Assert.Equal(2, publisher.Messages.Count);
        Assert.Equal(new OutboxBatchResult(0, 0, 0), failure.Confirmed);
        Assert.Equal(2, failure.CompletionFailures.Count);
        Assert.Equal(
            2,
            await CountAsync(Table, "lease_token IS NOT NULL AND dispatched_at IS NULL")
        );

        async Task DispatchWithoutNameAsync(string command)
        {
            var session = await Harness.OpenAsync();
            using var renamed = new BeforeCommand(
                sent =>
                    sent.Connection == session
                    && sent.CommandText.Contains(command, StringComparison.Ordinal),
                sent =>
                    sent.CommandText = sent.CommandText.Replace(
                        "gloaming_message_id",
                        "other_id",
                        StringComparison.Ordinal
                    )
            );
            await dispatcher.DispatchBatchAsync(session, 10, Token);
        }
    }

    // Two sessions hold the two messages that the batch lost. When the first lets go, the batch goes on
    // to the second message and waits there. The session that holds it then writes the first one, as a
    // successor does that records its outcomes in another order. If the batch still locked that message,
    // the two would wait for each other. The IDs ascend in claim order, so either order gives this one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Outcomes_WaitingForAMessageTheBatchLost_LockNoOtherMessageItLost(
        bool readCommittedSnapshot
    )
    {
        if (!readCommittedSnapshot)
            await SetReadCommittedSnapshotAsync(false);

        Assert.Equal(new OutboxBatchResult(1, 0, 2), await DispatchBesideASuccessorAsync(false));
        await ExecuteAsync($"DELETE FROM {Table}");
        Assert.Equal(new OutboxBatchResult(0, 1, 2), await DispatchBesideASuccessorAsync(true));
    }

    private async Task<OutboxBatchResult> DispatchBesideASuccessorAsync(bool failing)
    {
        OutgoingMessage[] messages =
        [
            .. new[] { Message(), Message(), Message() }.OrderBy(message => message.MessageId),
        ];
        for (int index = 0; index < messages.Length; index++)
        {
            await EnqueueAsync(messages[index]);
            await Harness.SetAsync(
                Harness.OutboxTable,
                messages[index].MessageId,
                $"available_at = DATEADD(hour, {index - messages.Length}, available_at)"
            );
        }

        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int offered = 0;
        var publisher = new RecordingPublisher
        {
            Failing = failing,
            OnPublish = async (_, token) =>
            {
                if (Interlocked.Increment(ref offered) == messages.Length)
                    claimed.SetResult();

                await publish.Task.WaitAsync(token);
            },
        };
        var session = await Harness.OpenAsync();
        var batch = Harness.Dispatcher(publisher).DispatchBatchAsync(session, 10, Token);
        await using var first = await Harness.BeginAsync();
        await using var second = await Harness.BeginAsync();
        try
        {
            await claimed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await ReplaceTokenAsync(messages[1], first.Transaction);
            await ReplaceTokenAsync(messages[2], second.Transaction);
            publish.SetResult();
            await Harness.WaitForBlockedSessionAsync(session.ServerProcessId);
            await first.CommitAsync();

            await ReplaceTokenAsync(messages[1], second.Transaction);
            Assert.False(batch.IsCompleted);
            await second.CommitAsync();
        }
        finally
        {
            publish.TrySetResult();
        }

        return await batch.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    // Another session holds every message of the batch. A consumer bounds a wait with LOCK_TIMEOUT, so
    // the completion waits that long once, and not once for each message.
    [Fact]
    public async Task Completion_WhoseLockWaitTimesOut_WaitsForNoOtherMessage()
    {
        const int messages = 10;
        for (int index = 0; index < messages; index++)
            await EnqueueAsync(Message());
        await using var other = await Harness.BeginAsync();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int offered = 0;
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                if (Interlocked.Increment(ref offered) == messages)
                {
                    await ExecuteAsync(
                        $"UPDATE {Table} SET correlation_id = N'held'",
                        other.Transaction
                    );
                    locked.SetResult();
                }

                await locked.Task.WaitAsync(token);
            },
        };
        var session = await Harness.OpenAsync();
        await using (var bound = session.CreateCommand())
        {
            bound.CommandText = "SET LOCK_TIMEOUT 1000";
            await bound.ExecuteNonQueryAsync(Token);
        }

        var failure = await Assert.ThrowsAsync<OutboxBatchNotConfirmedException>(() =>
            Harness
                .Dispatcher(publisher)
                .DispatchBatchAsync(session, messages, Token)
                .WaitAsync(TimeSpan.FromSeconds(5), Token)
        );

        Assert.Equal(messages, failure.CompletionFailures.Count);
        Assert.All(failure.CompletionFailures, completion =>
            Assert.Equal(1222, Assert.IsType<SqlException>(completion.InnerException).Number)
        );
        await other.RollbackAsync();
        Assert.Equal(0, await CountAsync(Table, "dispatched_at IS NOT NULL"));
    }

    // Another session has locked the whole table, so no hint skips its lock. A claim is several
    // statements, and each of them needs the table: the first one that times out ends the claim. An
    // empty dispatch of each form comes first, so that its compilation is not in the measured time.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claim_WhoseLockWaitTimesOut_WaitsForNoOtherStatement(
        bool readCommittedSnapshot
    )
    {
        if (!readCommittedSnapshot)
            await SetReadCommittedSnapshotAsync(false);

        var publisher = new RecordingPublisher();
        var dispatcher = Harness.Dispatcher(publisher);
        var session = await Harness.OpenAsync();
        var claims = new Dictionary<string, Func<Task>>
        {
            ["one message"] = () => dispatcher.DispatchNextAsync(session, Token),
            ["a batch"] = () => dispatcher.DispatchBatchAsync(session, 10, Token),
        };
        foreach (var claim in claims.Values)
            await claim();

        await EnqueueAsync(Message());
        await EnqueueAsync(Message());
        await using (var bound = session.CreateCommand())
        {
            bound.CommandText = "SET LOCK_TIMEOUT 1000";
            await bound.ExecuteNonQueryAsync(Token);
        }

        await using var other = await Harness.BeginAsync();
        await ExecuteAsync(
            $"DECLARE @rows int; SELECT @rows = COUNT(*) FROM {Table} WITH (TABLOCKX)",
            other.Transaction
        );
        List<string> repeated = [];
        foreach (var (name, claim) in claims)
        {
            var watch = Stopwatch.StartNew();
            var failure = await Assert.ThrowsAsync<SqlException>(claim);

            Assert.Equal(1222, failure.Number);
            if (watch.ElapsedMilliseconds >= 1750)
                repeated.Add($"The claim of {name} waited {watch.ElapsedMilliseconds} ms.");
        }

        Assert.Empty(repeated);
        await other.RollbackAsync();
        Assert.Empty(publisher.Messages);
        Assert.Equal(2, await CountAsync(Table, "lease_token IS NULL AND attempts = 0"));
    }

    private Task ReplaceTokenAsync(OutgoingMessage message, DbTransaction transaction) =>
        Harness.SetAsync(
            Harness.OutboxTable,
            message.MessageId,
            "lease_token = NEWID()",
            transaction: transaction
        );
}
