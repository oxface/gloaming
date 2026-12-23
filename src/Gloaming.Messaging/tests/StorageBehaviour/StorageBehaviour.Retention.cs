namespace Gloaming.Messaging.StorageBehaviour;

// Retention deletes finished work of one lane completed strictly before a cutoff that the database
// clock has passed, and keeps every other row.
public abstract partial class StorageBehaviour<TStore>
{
    private const string DeadLettered =
        "failure_count = 1, failures_since_redrive = 1, last_failed_at = @at, last_failure_code = 'review', dead_lettered_at = @at";

    [Fact]
    public async Task OutboxRetention_MessagesInEveryState_DeletesOnlyItsRoutesDispatchedBeforeCutoff()
    {
        await using var harness = await HarnessAsync();
        var old = Message();
        var atCutoff = Message();
        var pending = Message();
        var delayed = Message();
        var expired = Message();
        var leased = Message();
        var stopped = Message();
        var otherRoute = Message("billing.other");
        await EnqueueCommittedAsync(
            harness,
            old,
            atCutoff,
            pending,
            delayed,
            expired,
            leased,
            stopped,
            otherRoute
        );
        var now = await harness.DatabaseNowAsync();
        var cutoff = now.AddHours(-1);
        var before = cutoff.AddMinutes(-1);
        await SetAsync(old, "attempts = 1, dispatched_at = @at", before);
        await SetAsync(otherRoute, "attempts = 1, dispatched_at = @at", before);
        await SetAsync(atCutoff, "attempts = 1, dispatched_at = @at", cutoff);
        await SetAsync(delayed, "available_at = @at", now.AddHours(1));
        await SetAsync(expired, Leased(), before);
        await SetAsync(leased, Leased(), now.AddHours(1));
        await SetAsync(stopped, "attempts = 1, " + DeadLettered, before);

        // The batch joins the caller's transaction, so its rollback keeps every row.
        foreach (bool commits in new[] { false, true })
        {
            await using var transaction = await harness.BeginAsync();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>("completedBefore", () =>
                harness.DeleteCompletedAsync(transaction.Transaction, Route, now.AddMinutes(5))
            );
            Assert.Equal(
                1,
                await harness.DeleteCompletedAsync(transaction.Transaction, Route, cutoff)
            );
            if (commits)
                await transaction.CommitAsync();
            else
                await transaction.RollbackAsync();
        }

        await AssertMessagesAsync(
            harness,
            harness.OutboxTable,
            atCutoff.MessageId,
            pending.MessageId,
            delayed.MessageId,
            expired.MessageId,
            leased.MessageId,
            stopped.MessageId,
            otherRoute.MessageId
        );

        Task SetAsync(OutgoingMessage message, string assignments, DateTimeOffset at) =>
            harness.SetAsync(harness.OutboxTable, message.MessageId, assignments, at);

        static string Leased() =>
            $"attempts = 1, lease_token = '{Guid.NewGuid():D}', lease_until = @at";
    }

    [Fact]
    public async Task InboxRetention_ReceiptsInEveryState_DeletesOnlyItsLanesProcessedBeforeCutoff()
    {
        await using var harness = await HarnessAsync();
        var old = Incoming();
        var atCutoff = Incoming();
        var pending = Incoming();
        var delayed = Incoming();
        var stopped = Incoming();
        var otherProducer = Incoming("returns");
        var otherSubscription = Incoming();
        foreach (var message in new[] { old, atCutoff, pending, delayed, stopped, otherProducer })
            await ReceiveCommittedAsync(harness, message);
        await ReceiveCommittedAsync(harness, otherSubscription, "billing.audit");
        var now = await harness.DatabaseNowAsync();
        var cutoff = now.AddHours(-1);
        var before = cutoff.AddMinutes(-1);
        await SetAsync(old, "processed_at = @at", before);
        await SetAsync(otherProducer, "processed_at = @at", before);
        await SetAsync(otherSubscription, "processed_at = @at", before);
        await SetAsync(atCutoff, "processed_at = @at", cutoff);
        await SetAsync(delayed, "available_at = @at", now.AddHours(1));
        await SetAsync(stopped, DeadLettered, before);

        // The batch joins the caller's transaction, so its rollback keeps every row.
        foreach (bool commits in new[] { false, true })
        {
            await using var transaction = await harness.BeginAsync();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>("processedBefore", () =>
                harness.DeleteProcessedAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    now.AddMinutes(5)
                )
            );
            Assert.Equal(
                1,
                await harness.DeleteProcessedAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    cutoff
                )
            );
            if (commits)
                await transaction.CommitAsync();
            else
                await transaction.RollbackAsync();
        }

        await AssertMessagesAsync(
            harness,
            harness.InboxTable,
            atCutoff.MessageId,
            pending.MessageId,
            delayed.MessageId,
            stopped.MessageId,
            otherProducer.MessageId,
            otherSubscription.MessageId
        );

        Task SetAsync(IncomingMessage message, string assignments, DateTimeOffset at) =>
            harness.SetAsync(harness.InboxTable, message.MessageId, assignments, at);
    }

    // The table holds exactly these messages. Only the harness's quoted table name is concatenated.
    private static async Task AssertMessagesAsync(
        StorageHarness<TStore> harness,
        string table,
        params Guid[] expected
    )
    {
        await using var command = harness.Reads.CreateCommand();
        command.CommandText = "SELECT message_id FROM " + table;
        await using var reader = await command.ExecuteReaderAsync(Token);
        var stored = new List<Guid>();
        while (await reader.ReadAsync(Token))
            stored.Add(reader.GetGuid(0));

        Assert.Equal(expected.Order(), stored.Order());
    }
}
