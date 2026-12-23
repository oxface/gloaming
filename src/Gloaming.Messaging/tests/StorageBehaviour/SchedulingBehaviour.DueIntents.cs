using System.Data.Common;
using System.Text.Json;
using System.Transactions;

namespace Gloaming.Messaging.StorageBehaviour;

public abstract partial class SchedulingBehaviour<TStore>
{
    [Fact]
    public async Task DueIntent_OnRelease_ReachesThePublisherUnchangedAndOnce()
    {
        await using var harness = await HarnessAsync();
        var message = Complete();
        await harness.CommitAsync(transaction =>
            harness.DueIntents().StageAsync(transaction, Occurrence(), Due, message, Token)
        );
        Assert.Empty(await DispatchAsync(harness));

        Assert.Equal([message.MessageId], await ReleaseAsync(harness, Due));
        Assert.Empty(await ReleaseAsync(harness, Due.AddYears(1)));

        AssertSameEnvelope(message, Assert.Single(await DispatchAsync(harness)));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Released));
    }

    // Instants are compared and stored at whole microseconds.
    [Fact]
    public async Task Release_AtACutoff_TakesDueOccurrencesInDueOrderUpToTheMaximum()
    {
        await using var harness = await HarnessAsync();
        List<Guid> staged = [];
        for (int index = 4; index >= 0; index--)
            staged.Insert(
                0,
                (await StageAsync(harness, Occurrence(), Due.AddMicroseconds(index))).MessageId
            );

        Assert.Empty(await ReleaseAsync(harness, Due.AddMicroseconds(-1)));
        Assert.Equal(staged[..2], await ReleaseAsync(harness, Due.AddMicroseconds(3), maximum: 2));
        Assert.Equal(staged[2..4], await ReleaseAsync(harness, Due.AddMicroseconds(3)));
        Assert.Empty(await ReleaseAsync(harness, Due.AddMicroseconds(3)));

        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(
            staged[..4],
            (await DispatchAsync(harness)).Select(message => message.MessageId)
        );
    }

    // The caller's maximum is the only bound on one release.
    [Fact]
    public async Task Release_WithAMaximumOfFiveHundred_ReleasesFiveHundredOccurrences()
    {
        await using var harness = await HarnessAsync();
        var intents = harness.DueIntents();
        await harness.CommitAsync(async transaction =>
        {
            for (int index = 0; index < 501; index++)
                await intents.StageAsync(transaction, Occurrence(), Due, Message(), Token);
        });

        Assert.Equal(500, (await ReleaseAsync(harness, Due, maximum: 500)).Count);
        Assert.Equal(500L, await OutboxAsync(harness));
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
    }

    [Fact]
    public async Task Scopes_DifferingOnlyInCase_DoNotShareReleaseOrSuppression()
    {
        await using var harness = await HarnessAsync();
        var schedule = Guid.NewGuid();
        var upper = await StageAsync(harness, Occurrence("Tenant", schedule), Due);
        // Due first, so it would take the batch's one place if release looked beyond its scope.
        await StageAsync(harness, Occurrence("tenant", schedule), Due.AddDays(-1));

        Assert.Equal(
            [upper.MessageId],
            await ReleaseAsync(harness, Due, maximum: 1, scope: "Tenant")
        );
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(
            new(0, false),
            await harness.CommitAsync(transaction =>
                harness
                    .DueIntents()
                    .SuppressPendingAsync(transaction, "Tenant", schedule, 100, Token)
            )
        );
        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
    }

    [Fact]
    public async Task Suppression_OfEachOccurrenceState_ReportsItAndKeepsCancelledOnesUnreleased()
    {
        await using var harness = await HarnessAsync();
        var cancelled = Occurrence();
        var released = Occurrence();
        await StageAsync(harness, cancelled, Due);

        Assert.Equal(DueIntentSuppression.Suppressed, await SuppressAsync(harness, cancelled));
        Assert.Equal(
            DueIntentSuppression.AlreadyCancelled,
            await SuppressAsync(harness, cancelled)
        );
        Assert.Empty(await ReleaseAsync(harness, Due));

        await StageAsync(harness, released, Due);
        Assert.Single(await ReleaseAsync(harness, Due));
        Assert.Equal(DueIntentSuppression.AlreadyReleased, await SuppressAsync(harness, released));
        Assert.Equal(DueIntentSuppression.Missing, await SuppressAsync(harness, Occurrence()));
        Assert.Equal(1L, await OutboxAsync(harness));
    }

    [Fact]
    public async Task BatchSuppression_OfOneSchedule_CancelsItsEarliestPendingOccurrences()
    {
        await using var harness = await HarnessAsync();
        var schedule = Guid.NewGuid();
        await StageAsync(harness, Occurrence(schedule: schedule), Due.AddDays(-1));
        Assert.Single(await ReleaseAsync(harness, Due.AddDays(-1)));
        List<Guid> staged = [];
        for (int day = 0; day < 3; day++)
            staged.Add(
                (
                    await StageAsync(harness, Occurrence(schedule: schedule), Due.AddDays(day))
                ).MessageId
            );
        var other = await StageAsync(harness, Occurrence(), Due);

        Assert.Equal(new(2, true), await SuppressPendingAsync(2));
        Assert.Equal([other.MessageId, staged[2]], await ReleaseAsync(harness, Due.AddYears(1)));
        Assert.Equal(new(0, false), await SuppressPendingAsync(2));
        Assert.Equal(2L, await IntentsAsync(harness, DueIntentState.Cancelled));
        Assert.Equal(3L, await IntentsAsync(harness, DueIntentState.Released));

        Task<DueIntentBatchSuppression> SuppressPendingAsync(int maximum) =>
            harness.CommitAsync(transaction =>
                harness
                    .DueIntents()
                    .SuppressPendingAsync(transaction, Scope, schedule, maximum, Token)
            );
    }

    // Retention deletes a scope's released and cancelled occurrences, earliest closed first. The due
    // instants run the other way, so a batch chosen by them would take other rows.
    [Fact]
    public async Task DueIntentRetention_OccurrencesInEveryState_DeletesOnlyItsScopesClosedBeforeCutoffInBatches()
    {
        await using var harness = await HarnessAsync();
        var cutoff = (await harness.Storage.DatabaseNowAsync()).AddHours(-1);
        var firstKey = Occurrence();
        var first = await StageAsync(harness, firstKey, Due.AddDays(-1));
        var third = await StageAsync(harness, Occurrence(), Due.AddDays(-3));
        var atCutoff = await StageAsync(harness, Occurrence(), Due.AddDays(-4));
        var otherScope = await StageAsync(harness, Occurrence("other"), Due.AddDays(-5));
        Assert.Equal(3, (await ReleaseAsync(harness, Due)).Count);
        Assert.Single(await ReleaseAsync(harness, Due, scope: "other"));
        var secondKey = Occurrence();
        var second = await StageAsync(harness, secondKey, Due.AddDays(-2));
        Assert.Equal(DueIntentSuppression.Suppressed, await SuppressAsync(harness, secondKey));
        var pending = await StageAsync(harness, Occurrence(), Due.AddYears(-10));
        await ClosedAtAsync(first, cutoff.AddMinutes(-3));
        await ClosedAtAsync(second, cutoff.AddMinutes(-2));
        await ClosedAtAsync(third, cutoff.AddMinutes(-1));
        await ClosedAtAsync(atCutoff, cutoff);
        await ClosedAtAsync(otherScope, cutoff.AddMinutes(-4));

        // The batch joins the caller's transaction, so its rollback keeps every row.
        await harness.RolledBackAsync(async transaction =>
            Assert.Equal(2, await harness.DeleteClosedAsync(transaction, Scope, cutoff, 2))
        );
        await AssertStoredAsync(first, second, third, atCutoff, pending, otherScope);

        Assert.Equal(2, await DeleteAsync());
        await AssertStoredAsync(third, atCutoff, pending, otherScope);
        Assert.Equal(1, await DeleteAsync());
        await AssertStoredAsync(atCutoff, pending, otherScope);
        Assert.Equal(0, await DeleteAsync());

        // The deleted row was what refused its key.
        Assert.Equal(DueIntentSuppression.Missing, await SuppressAsync(harness, firstKey));
        await StageAsync(harness, firstKey, Due);

        Task<int> DeleteAsync() =>
            harness.CommitAsync(transaction =>
                harness.DeleteClosedAsync(transaction, Scope, cutoff, 2)
            );

        Task ClosedAtAsync(OutgoingMessage message, DateTimeOffset at) =>
            harness.Storage.SetAsync(
                harness.DueIntentTable,
                message.MessageId,
                "closed_at = @at",
                at
            );

        async Task AssertStoredAsync(params OutgoingMessage[] expected)
        {
            await using var command = harness.Storage.Reads.CreateCommand();
            command.CommandText = "SELECT message_id FROM " + harness.DueIntentTable;
            await using var reader = await command.ExecuteReaderAsync(Token);
            List<Guid> stored = [];
            while (await reader.ReadAsync(Token))
                stored.Add(reader.GetGuid(0));

            Assert.Equal(expected.Select(message => message.MessageId).Order(), stored.Order());
        }
    }

    // One occurrence closed by each operation that closes one: two long after they were due, one long
    // before. The database's clock at that moment decides, not the due instant.
    [Fact]
    public async Task DueIntentRetention_OccurrencesClosedFarFromTheirDueInstant_AreKeptUntilCutoffPassesTheirClosingTime()
    {
        await using var harness = await HarnessAsync();
        var overdue = Due.AddYears(-10);
        await StageAsync(harness, Occurrence(), overdue);
        Assert.Single(await ReleaseAsync(harness, overdue));
        var schedule = Guid.NewGuid();
        await StageAsync(harness, Occurrence(schedule: schedule), overdue);
        Assert.Equal(
            new(1, false),
            await harness.CommitAsync(transaction =>
                harness.DueIntents().SuppressPendingAsync(transaction, Scope, schedule, 1, Token)
            )
        );
        var early = Occurrence();
        await StageAsync(harness, early, Due.AddYears(100));
        Assert.Equal(DueIntentSuppression.Suppressed, await SuppressAsync(harness, early));

        var hourAgo = (await harness.Storage.DatabaseNowAsync()).AddHours(-1);
        Assert.Equal(0, await DeleteAsync(hourAgo));
        Assert.Equal(3, await DeleteAsync(await harness.Storage.CutoffAfterCompletedWorkAsync()));

        Task<int> DeleteAsync(DateTimeOffset cutoff) =>
            harness.CommitAsync(transaction =>
                harness.DeleteClosedAsync(transaction, Scope, cutoff, 100)
            );
    }

    // Each operation writes at once, so nothing but the caller's transaction decides whether it
    // lasts.
    [Fact]
    public async Task StagingReleaseAndSuppression_BeforeACallerRollback_RollBackWithTheCallerTransaction()
    {
        await using var harness = await HarnessAsync();
        var schedule = Guid.NewGuid();
        var key = Occurrence(schedule: schedule);
        var intents = harness.DueIntents();

        await harness.RolledBackAsync(transaction =>
            intents.StageAsync(transaction, key, Due, Message(), Token)
        );
        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));

        await StageAsync(harness, key, Due);
        await harness.RolledBackAsync(async transaction =>
            Assert.Single(await intents.ReleaseAsync(transaction, Scope, Due, 1, Token))
        );
        await harness.RolledBackAsync(async transaction =>
            Assert.Equal(
                DueIntentSuppression.Suppressed,
                await intents.SuppressAsync(transaction, key, Token)
            )
        );
        await harness.RolledBackAsync(async transaction =>
            Assert.Equal(
                new(1, false),
                await intents.SuppressPendingAsync(transaction, Scope, schedule, 1, Token)
            )
        );

        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(0L, await OutboxAsync(harness));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Staging_ReusedOccurrenceOrDeliveryIdentity_FailsAtTheDatabaseAndKeepsTheFirst(
        bool reuseKey
    )
    {
        await using var harness = await HarnessAsync();
        var key = Occurrence();
        var first = await StageAsync(harness, key, Due);
        await using (var transaction = await harness.Storage.BeginAsync())
        {
            await Assert.ThrowsAnyAsync<DbException>(() =>
                harness
                    .DueIntents()
                    .StageAsync(
                        transaction.Transaction,
                        reuseKey ? key : Occurrence(),
                        Due.AddDays(1),
                        reuseKey ? Message() : first,
                        Token
                    )
            );
            await transaction.RollbackAsync();
        }

        Assert.Equal([first.MessageId], await ReleaseAsync(harness, Due.AddYears(1)));
    }

    // A producer that enqueued an occurrence's delivery identity itself blocks the scope's release;
    // suppressing that occurrence by key lets the rest go.
    [Fact]
    public async Task Release_WithADeliveryIdentityTheOutboxHolds_FailsUntilThatOccurrenceIsSuppressed()
    {
        await using var harness = await HarnessAsync();
        var key = Occurrence();
        var duplicate = await StageAsync(harness, key, Due);
        var healthy = await StageAsync(harness, Occurrence(), Due.AddDays(1));
        await harness.CommitAsync(transaction =>
            harness.Storage.Outbox.EnqueueAsync(transaction, duplicate, Token)
        );

        await using (var transaction = await harness.Storage.BeginAsync())
        {
            await Assert.ThrowsAnyAsync<DbException>(() =>
                harness
                    .DueIntents()
                    .ReleaseAsync(transaction.Transaction, Scope, Due.AddDays(1), 100, Token)
            );
            await transaction.RollbackAsync();
        }

        Assert.Equal(2L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(1L, await OutboxAsync(harness));

        Assert.Equal(DueIntentSuppression.Suppressed, await SuppressAsync(harness, key));
        Assert.Equal([healthy.MessageId], await ReleaseAsync(harness, Due.AddDays(1)));
    }

    // Release copies the stored columns without rebuilding the envelope, so a row that current
    // admission rejects reaches the outbox, where the dispatcher dead-letters it.
    [Fact]
    public async Task UnreadableOccurrence_AfterRelease_IsDeadLetteredWithoutBlockingLaterWork()
    {
        await using var harness = await HarnessAsync();
        var unreadable = await StageAsync(harness, Occurrence(), Due);
        var healthy = await StageAsync(harness, Occurrence(), Due.AddDays(1));
        Assert.Equal(
            1,
            await harness.ExecuteAsync(
                $"UPDATE {harness.DueIntentTable} SET message_name = ' ' WHERE message_id = '{unreadable.MessageId:D}'"
            )
        );

        Assert.Equal(
            [unreadable.MessageId, healthy.MessageId],
            await ReleaseAsync(harness, Due.AddDays(1))
        );
        Assert.Equal(healthy.MessageId, Assert.Single(await DispatchAsync(harness)).MessageId);
        Assert.Equal(
            1L,
            await harness.CountAsync(
                harness.Storage.OutboxTable,
                $"dead_lettered_at IS NOT NULL AND message_id = '{unreadable.MessageId:D}'"
            )
        );
    }

    // The budget applies once, where the payload enters the database.
    [Fact]
    public async Task PayloadBudget_OfTheDueIntentStore_AppliesToStagingButNotToRelease()
    {
        const int budget = 64;
        await using var harness = await HarnessAsync();
        var intents = harness.DueIntents(budget);
        await RefusedAsync<JsonException>(harness, transaction =>
            intents.StageAsync(transaction, Occurrence(), Due, Payload(budget + 1), Token)
        );
        Assert.Equal(0L, await harness.CountAsync(harness.DueIntentTable));

        var fits = Payload(budget);
        await harness.CommitAsync(transaction =>
            intents.StageAsync(transaction, Occurrence(), Due, fits, Token)
        );
        Assert.Equal(
            [fits.MessageId],
            await harness.CommitAsync(transaction =>
                harness.DueIntents(1).ReleaseAsync(transaction, Scope, Due, 1, Token)
            )
        );

        static OutgoingMessage Payload(int bytes) =>
            new(Guid.NewGuid(), "billing.route", "billing.reminder", 1, Sized(bytes));
    }

    [Fact]
    public async Task DueIntentArgument_OutsideTheContract_IsRejectedAndChangesNothing()
    {
        await using var harness = await HarnessAsync();
        var key = Occurrence();
        await StageAsync(harness, key, Due);
        var intents = harness.DueIntents();
        foreach (var instant in new[] { Due.AddTicks(1), Due.ToOffset(TimeSpan.FromHours(2)) })
        {
            await ArgumentAsync("dueAt", transaction =>
                intents.StageAsync(transaction, Occurrence(), instant, Message(), Token)
            );
            await ArgumentAsync("cutoff", transaction =>
                intents.ReleaseAsync(transaction, Scope, instant, 1, Token)
            );
        }

        await ArgumentAsync("maximum", transaction =>
            intents.ReleaseAsync(transaction, Scope, Due, 0, Token)
        );
        await ArgumentAsync("maximum", transaction =>
            intents.SuppressPendingAsync(transaction, Scope, key.ScheduleId, 0, Token)
        );
        await ArgumentAsync("scopeKey", transaction =>
            intents.ReleaseAsync(transaction, "billing ", Due, 1, Token)
        );
        await ArgumentAsync("scopeKey", transaction =>
            intents.SuppressPendingAsync(transaction, "billing ", key.ScheduleId, 1, Token)
        );
        await ArgumentAsync("scheduleId", transaction =>
            intents.SuppressPendingAsync(transaction, Scope, Guid.Empty, 1, Token)
        );

        var now = await harness.Storage.DatabaseNowAsync();
        await ArgumentAsync("scopeKey", transaction =>
            harness.DeleteClosedAsync(transaction, "billing ", now, 1)
        );
        foreach (int size in new[] { 0, MessagingStorageRules.MaximumRetentionBatchSize + 1 })
            await ArgumentAsync("batchSize", transaction =>
                harness.DeleteClosedAsync(transaction, Scope, now, size)
            );

        Assert.Equal(1L, await IntentsAsync(harness, DueIntentState.Pending));
        Assert.Equal(1L, await harness.CountAsync(harness.DueIntentTable));

        async Task ArgumentAsync(string name, Func<DbTransaction, Task> call)
        {
            await using var transaction = await harness.Storage.BeginAsync();
            var refused = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                call(transaction.Transaction)
            );
            Assert.Equal(name, refused.ParamName);
            await transaction.CommitAsync();
        }
    }

    // No contribution call here reaches the outbox or the due intents: the set stays open, and the
    // new one has no timeout signal to stage. So only the call's own check can refuse it.
    [Fact]
    public async Task SchedulingOperations_BesideAnAmbientTransaction_AreRejected()
    {
        await using var harness = await HarnessAsync();
        var set = Set();
        await RegisterAsync(harness, set, Definition());
        var intents = harness.DueIntents();
        var sets = harness.ContributionSets();
        await using var transaction = await harness.Storage.BeginAsync();
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        foreach (
            var call in new Func<DbTransaction, Task>[]
            {
                tx => intents.StageAsync(tx, Occurrence(), Due, Message(), Token),
                tx => intents.SuppressAsync(tx, Occurrence(), Token),
                tx => intents.SuppressPendingAsync(tx, Scope, Guid.NewGuid(), 1, Token),
                tx => intents.ReleaseAsync(tx, Scope, Due, 1, Token),
                tx => harness.DeleteClosedAsync(tx, Scope, DateTimeOffset.UnixEpoch, 1),
                tx => sets.RegisterAsync(tx, Set(), new(["ana"], 1, Message(), null), Token),
                tx => sets.AddAsync(tx, set, "ana", Value(), Token),
                tx => sets.TimeoutAsync(tx, set, Due.AddMinutes(-1), Token),
            }
        )
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                call(transaction.Transaction)
            );
    }
}
