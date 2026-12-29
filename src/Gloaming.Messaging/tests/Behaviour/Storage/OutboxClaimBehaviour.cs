using Microsoft.Extensions.Time.Testing;

namespace Gloaming.Messaging.StorageBehaviour;

// Which messages a dispatcher claims, and what its claim holds until the lease ends. Dispatchers on
// their own connections share one table. No transaction is held while a message is published, so this
// holds on a single-writer database too.
public abstract class OutboxClaimBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // The selected keys are values, compared exactly: a key that reads like SQL selects its own
    // route and not the same text in another case.
    [Fact]
    public async Task RouteSelection_KeyResemblingSql_ClaimsOnlyMessagesOfTheExactRoute()
    {
        const string selected = "Route'); DROP TABLE billing; --";
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message(selected.ToLowerInvariant()));
        var included = Message(selected);
        await EnqueueCommittedAsync(harness, included);
        var publisher = new RecordingPublisher();
        var dispatcher = Selecting(harness, publisher, selected, "billing.cancelled");
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );

        Assert.Equal(included.MessageId, Assert.Single(publisher.Messages).MessageId);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 0 AND revision = 0 AND lease_token IS NULL AND dispatched_at IS NULL"
            )
        );
    }

    [Fact]
    public async Task Routes_LeftUnset_SelectEveryRoute()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message("billing.first"));
        await EnqueueCommittedAsync(harness, Message("billing.second"));
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher, options: new());
        var connection = await harness.DispatchConnectionAsync();

        await dispatcher.DispatchAsync(connection, 1, Token);
        await dispatcher.DispatchAsync(connection, 1, Token);

        Assert.Equal(
            (IEnumerable<string>)["billing.first", "billing.second"],
            publisher.Messages.Select(message => message.RouteKey).Order()
        );
    }

    [Fact]
    public async Task Dispatcher_SelectingAnotherRoute_PublishesWhileTheFirstRoutesPublisherIsBlocked()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message("first"), Message("second"));
        var blocked = new BlockedPublisher();
        var pending = Selecting(harness, blocked, "first")
            .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token);
        try
        {
            Assert.Equal(
                "first",
                (await blocked.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token)).RouteKey
            );
            var publisher = new RecordingPublisher();
            Assert.Equal(
                new OutboxDispatchResult(1, 0, 0),
                await Selecting(harness, publisher, "second")
                    .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
                    .WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.Equal("second", Assert.Single(publisher.Messages).RouteKey);
        }
        finally
        {
            blocked.Release();
        }

        Assert.Equal(new OutboxDispatchResult(1, 0, 0), await pending);
    }

    // Pending is Eligible, Delayed and Leased together; a live lease counts as leased even when the
    // message is also delayed, and an expired one does not count. Reading changes no row.
    [Fact]
    public async Task Backlog_MessagesInEveryState_PartitionsOneRouteAndAgesItsOldestEligible()
    {
        await using var harness = await HarnessAsync();
        var messages = Enumerable.Range(0, 7).Select(_ => Message()).ToArray();
        await EnqueueCommittedAsync(harness, [.. messages, Message("billing.other")]);
        var now = await harness.DatabaseNowAsync();
        var oldest = now.AddMinutes(-10);
        await SetAsync(0, "queued_at = @at", oldest);
        await SetAsync(1, Leased(), now.AddMinutes(-1));
        await SetAsync(2, "available_at = @at", now.AddHours(1));
        await SetAsync(3, Leased(), now.AddHours(1));
        await SetAsync(4, "available_at = @at", now.AddHours(1));
        await SetAsync(4, Leased(), now.AddHours(1));
        await SetAsync(
            5,
            "attempts = 1, failure_count = 1, failures_since_redrive = 1, last_failed_at = @at, last_failure_code = 'review', dead_lettered_at = @at",
            now
        );
        await SetAsync(6, "attempts = 1, dispatched_at = @at", now);

        var backlog = await ReadAsync(harness, tx => harness.BacklogAsync(tx, Route));

        Assert.Equal((5L, 2L, 1L, 2L, 1L), Counts(backlog));
        Assert.Equal(TimeSpan.Zero, backlog.ObservedAt.Offset);
        Assert.Equal(backlog.ObservedAt - oldest, backlog.OldestEligibleAge);
        await harness.ExpireOutboxLeaseAsync(messages[3].MessageId);
        await harness.ExpireOutboxLeaseAsync(messages[4].MessageId);
        Assert.Equal(
            (5L, 3L, 2L, 0L, 1L),
            Counts(await ReadAsync(harness, tx => harness.BacklogAsync(tx, Route)))
        );
        Assert.Equal(
            3L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "lease_token IS NOT NULL AND attempts = 1 AND revision = 0"
            )
        );

        Task SetAsync(int index, string assignments, DateTimeOffset at) =>
            harness.SetAsync(harness.OutboxTable, messages[index].MessageId, assignments, at);

        static string Leased() =>
            $"attempts = 1, lease_token = '{Guid.NewGuid():D}', lease_until = @at";

        static (long, long, long, long, long) Counts(OutboxBacklogSnapshot backlog) =>
            (
                backlog.Pending,
                backlog.Eligible,
                backlog.Delayed,
                backlog.Leased,
                backlog.DeadLetters
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationOutcome_AfterLeaseExpiryWithNoReclaim_IsStillRecorded(
        bool lateFailure
    )
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        var late = new BlockedPublisher(lateFailure);
        var dispatch = harness
            .Dispatcher(late, new OutboxPolicy<TStore>("billing.publish-failed"))
            .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token);
        try
        {
            await late.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
            // Expiry permits a successor, but none claims: the token still fences the outcome to
            // this claim, so the late outcome is recorded.
            await harness.ExpireOutboxLeaseAsync(message.MessageId);
            late.Release();
            Assert.Equal(
                lateFailure ? new OutboxDispatchResult(0, 1, 0) : new OutboxDispatchResult(1, 0, 0),
                await dispatch.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
        }
        finally
        {
            late.Release();
        }

        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                lateFailure
                    ? "dead_lettered_at IS NOT NULL AND dispatched_at IS NULL AND lease_token IS NULL AND attempts = 1 AND failure_count = 1"
                    : "dispatched_at IS NOT NULL AND dead_lettered_at IS NULL AND lease_token IS NULL AND attempts = 1 AND failure_count = 0"
            )
        );
        var publisher = new RecordingPublisher();
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        Assert.Empty(publisher.Messages);
    }

    // The policy decides on the counts its claim returned, before the fenced write. When a
    // successor has claimed the message and recorded its own failure meanwhile, that decision is
    // dropped.
    [Fact]
    public async Task StaleClaim_FailingAfterItsSuccessorsFailure_ChangesNoRowAndReportsTheLostClaim()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var successorConnection = await harness.DispatchConnectionAsync();
        var successor = harness.Dispatcher(new RecordingPublisher { Failing = true });
        object[]? recorded = null;
        var publisher = new RecordingPublisher
        {
            Failing = true,
            OnPublish = async (_, token) =>
            {
                await harness.ExpireOutboxLeaseAsync(message.MessageId);
                Assert.Equal(
                    new OutboxDispatchResult(0, 1, 0),
                    await successor.DispatchAsync(successorConnection, 1, token)
                );
                recorded = await ReadOutboxStateAsync(harness);
            },
        };
        List<(long Lifetime, long SinceRedrive)> proposed = [];
        var policy = new OutboxPolicy<TStore>(failure =>
        {
            proposed.Add((failure.FailureCount, failure.FailuresSinceRedrive));
            return new FailureDecision.DeadLetter("billing.stale");
        });

        Assert.Equal(
            new OutboxDispatchResult(0, 0, 1),
            await harness
                .Dispatcher(publisher, policy)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );

        Assert.Equal([(1L, 1L)], proposed);
        Assert.NotNull(recorded);
        Assert.Equal(recorded, await ReadOutboxStateAsync(harness));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 2 AND failure_count = 1 AND failures_since_redrive = 1 AND lease_token IS NULL AND dead_lettered_at IS NULL"
            )
        );
    }

    // The claim's token fences the late success even after the successor's dead letter is
    // redriven and the message holds no claim at all.
    [Fact]
    public async Task ObsoletePublisher_CompletingAfterItsSuccessorsDeadLetterIsRedriven_ChangesNoRow()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var late = new BlockedPublisher();
        var stale = harness
            .Dispatcher(late)
            .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token);
        try
        {
            await late.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await harness.ExpireOutboxLeaseAsync(message.MessageId);
            Assert.Equal(
                new OutboxDispatchResult(0, 1, 0),
                await harness
                    .Dispatcher(
                        new RecordingPublisher { Failing = true },
                        new OutboxPolicy<TStore>("billing.stopped")
                    )
                    .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
            );
            await using (var transaction = await harness.BeginAsync())
            {
                var letter = await harness.OutboxDeadLetters.GetAsync(
                    transaction.Transaction,
                    Route,
                    message.MessageId,
                    Token
                );
                Assert.NotNull(letter);
                Assert.Equal(
                    DeadLetterRedriveResult.Redriven,
                    await harness.OutboxDeadLetters.RedriveAsync(
                        transaction.Transaction,
                        Route,
                        message.MessageId,
                        letter.Revision,
                        Token
                    )
                );
                await transaction.CommitAsync();
            }

            Assert.Equal(
                1L,
                await CountAsync(
                    harness,
                    harness.OutboxTable,
                    "attempts = 2 AND failure_count = 1 AND failures_since_redrive = 0 AND dead_lettered_at IS NULL AND lease_token IS NULL"
                )
            );
            object[] redriven = await ReadOutboxStateAsync(harness);
            late.Release();
            Assert.Equal(
                new OutboxDispatchResult(0, 0, 1),
                await stale.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            // The late publication succeeded: a failed one would be reported the same way.
            Assert.True(late.Accepted);
            Assert.Equal(redriven, await ReadOutboxStateAsync(harness));
        }
        finally
        {
            // Also after a failed assertion, the dispatch ends before the harness closes its
            // connection.
            late.Release();
            await ((Task)stale).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing
                    | ConfigureAwaitOptions.ContinueOnCapturedContext
            );
        }
    }

    [Fact]
    public async Task Backlog_OfAnEmptyRoute_IsAnObservedEmptySnapshot()
    {
        await using var harness = await HarnessAsync();

        var backlog = await ReadAsync(harness, tx => harness.BacklogAsync(tx, Route));

        Assert.Equal(
            (0L, 0L, 0L, 0L, 0L),
            (
                backlog.Pending,
                backlog.Eligible,
                backlog.Delayed,
                backlog.Leased,
                backlog.DeadLetters
            )
        );
        Assert.Null(backlog.OldestEligibleAge);
        Assert.NotEqual(default, backlog.ObservedAt);
    }

    [Fact]
    public async Task OutboxDispatch_CancelledDuringPublication_LeavesAnUnchargedClaimReclaimableAfterExpiry()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var blocked = new BlockedPublisher();
        var dispatch = harness
            .Dispatcher(blocked)
            .DispatchAsync(await harness.DispatchConnectionAsync(), 1, cancellation.Token);
        await blocked.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "lease_token IS NOT NULL AND dispatched_at IS NULL AND attempts = 1 AND failure_count = 0"
            )
        );
        await harness.ExpireOutboxLeaseAsync(message.MessageId);
        var publisher = new RecordingPublisher();
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    // The dispatcher cancels a publisher at three quarters of the lease and records the failure
    // while the claim still holds, so no successor can claim the row before the charge. The fake
    // clock reaches the deadline at once, so lease_until is still ahead on the database clock.
    [Fact]
    public async Task Publisher_SlowerThanTheLease_IsCancelledAndChargedWithoutBlockingItsRoute()
    {
        await using var harness = await HarnessAsync();
        var slow = Message();
        var later = Message();
        await EnqueueCommittedAsync(harness, slow);
        await EnqueueCommittedAsync(harness, later);
        // Two messages can be stored at the same time, and a claim promises no order between them.
        await harness.SetAsync(
            harness.OutboxTable,
            slow.MessageId,
            "available_at = @at",
            (await harness.DatabaseNowAsync()).AddMinutes(-1)
        );
        OutboxFailure? charged = null;
        object? leaseUntil = null;
        var clock = new FakeTimeProvider();
        var publisher = new RecordingPublisher
        {
            OnPublish = async (message, token) =>
            {
                if (message.MessageId != slow.MessageId)
                    return;

                leaseUntil = (
                    await RowAsync(harness, harness.OutboxTable, slow.MessageId, "lease_until")
                )[0];
                clock.Advance(TimeSpan.FromSeconds(45));
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
        };
        var dispatcher = harness.Dispatcher(
            publisher,
            new OutboxPolicy<TStore>(failure =>
            {
                charged = failure;
                return new FailureDecision.RetryAfter(TimeSpan.FromMinutes(5), "slow");
            }),
            new() { LeaseDuration = TimeSpan.FromMinutes(1), RetryDelay = TimeSpan.Zero },
            clock
        );
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher
                .DispatchAsync(connection, 1, Token)
                .WaitAsync(TimeSpan.FromSeconds(10), Token)
        );

        Assert.NotNull(charged);
        var timedOut = Assert.IsType<TimeoutException>(charged.Exception);
        Assert.IsAssignableFrom<OperationCanceledException>(timedOut.InnerException);
        Assert.Equal(slow.MessageId, charged.Message.MessageId);
        Assert.Equal(1, charged.FailureCount);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "failure_count = 1 AND last_failure_code = 'slow' AND lease_token IS NULL AND dispatched_at IS NULL"
            )
        );
        object failedAt = (
            await RowAsync(harness, harness.OutboxTable, slow.MessageId, "last_failed_at")
        )[0];
        Assert.True(
            Comparer<object>.Default.Compare(failedAt, leaseUntil) < 0,
            $"The failure was recorded at {failedAt}, after the lease ended at {leaseUntil}."
        );
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(later.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    private static IOutboxDispatcher<TStore> Selecting(
        StorageHarness<TStore> harness,
        IMessagePublisher publisher,
        params string[] routeKeys
    ) =>
        harness.Dispatcher(
            publisher,
            options: new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.Zero,
                Routes = new OutboxRoutes.Only(routeKeys),
            }
        );
}
