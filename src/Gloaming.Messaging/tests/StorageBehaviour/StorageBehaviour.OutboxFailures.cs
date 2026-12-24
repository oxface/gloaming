using System.Data.Common;
using Microsoft.Extensions.Time.Testing;

namespace Gloaming.Messaging.StorageBehaviour;

// What the outbox dispatcher retains when publication, completion or accounting does not succeed,
// and which messages a claim selects.
public abstract partial class StorageBehaviour<TStore>
{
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
            .DispatchNextAsync(await harness.DispatchConnectionAsync(), cancellation.Token);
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
            OutboxDispatchResult.Published,
            await harness
                .Dispatcher(publisher)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationOutcome_AfterCancellation_IsStillRecorded(bool fails)
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var publisher = new RecordingPublisher
        {
            Failing = fails,
            OnPublish = (_, _) => cancellation.CancelAsync(),
        };

        Assert.Equal(
            fails ? OutboxDispatchResult.FailureRecorded : OutboxDispatchResult.Published,
            await harness
                .Dispatcher(publisher)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), cancellation.Token)
        );

        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                fails
                    ? "lease_token IS NULL AND failure_count = 1 AND dispatched_at IS NULL"
                    : "lease_token IS NULL AND failure_count = 0 AND dispatched_at IS NOT NULL"
            )
        );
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
            OutboxDispatchResult.FailureRecorded,
            await dispatcher
                .DispatchNextAsync(connection, Token)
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
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(later.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    [Fact]
    public async Task Publication_WhoseCompletionTheDatabaseRefuses_IsRepeatedWithTheSameIdAndPayload()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        await harness.RefuseWritesUnlessAsync(harness.OutboxTable, "dispatched_at IS NULL");
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);

        var failure = await Assert.ThrowsAsync<OutboxCompletionException>(async () =>
            await dispatcher.DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );

        Assert.Equal(message.MessageId, failure.MessageId);
        AssertRefusedWrite(failure.InnerException);
        await harness.AllowWritesAsync(harness.OutboxTable);
        await harness.ExpireOutboxLeaseAsync(message.MessageId);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        Assert.Equal(2, publisher.Messages.Count);
        Assert.All(publisher.Messages, accepted =>
        {
            Assert.Equal(message.MessageId, accepted.MessageId);
            Assert.Equal(message.Payload.GetRawText(), accepted.Payload.GetRawText());
        });
    }

    [Fact]
    public async Task OutboxFailure_RefusedByTheDatabase_KeepsBothErrorsAndTheCommittedClaim()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var publication = new IOException("network failed");
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, _) =>
            {
                await harness.RefuseWritesUnlessAsync(
                    harness.OutboxTable,
                    "lease_token IS NOT NULL"
                );
                throw publication;
            },
        };

        var failure = await UnconfirmedAsync(harness, message, publisher, failurePolicy: null);

        Assert.Same(publication, failure.InnerException);
        Assert.Same(publication, failure.PublicationFailure);
        AssertRefusedWrite(failure.AccountingFailure);
    }

    // The claim returns both counts, and only a redrive makes them differ.
    [Fact]
    public async Task OutboxPolicy_FailureAfterARedrive_SeesTheLifetimeCountAndTheCountSinceTheRedrive()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        List<(long Lifetime, long SinceRedrive)> seen = [];
        var policy = new OutboxPolicy<TStore>(failure =>
        {
            seen.Add((failure.FailureCount, failure.FailuresSinceRedrive));
            return new FailureDecision.DeadLetter("billing.stopped");
        });
        var dispatcher = harness.Dispatcher(new RecordingPublisher { Failing = true }, policy);
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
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
                await harness.OutboxDeadLetters.RetryAsync(
                    transaction.Transaction,
                    Route,
                    letter.MessageId,
                    letter.Revision,
                    Token
                )
            );
            await transaction.CommitAsync();
        }
        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
        );

        Assert.Equal([(1L, 1L), (2L, 1L)], seen);
    }

    // A policy that throws, or decides nothing the store can record, leaves the failure uncharged
    // under the committed claim and keeps both errors.
    [Theory]
    [InlineData("throw")]
    [InlineData("null")]
    [InlineData("delay")]
    [InlineData("code")]
    public async Task OutboxFailure_PolicyGivesNoRecordableDecision_KeepsBothErrorsAndTheCommittedClaim(
        string fault
    )
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var publication = new IOException("network failed");
        var publisher = new RecordingPublisher { OnPublish = (_, _) => throw publication };
        var classification = new InvalidOperationException("classification failed");
        var policy = new OutboxPolicy<TStore>(_ =>
            fault switch
            {
                "throw" => throw classification,
                "null" => null!,
                "delay" => new FailureDecision.RetryAfter(TimeSpan.FromTicks(-1), "invalid"),
                _ => new FailureDecision.DeadLetter(new string('c', 129)),
            }
        );

        var failure = await UnconfirmedAsync(harness, message, publisher, policy);

        Assert.Same(publication, failure.PublicationFailure);
        if (fault == "throw")
            Assert.Same(classification, failure.AccountingFailure);
        else
            Assert.IsType<InvalidOperationException>(failure.AccountingFailure);
    }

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
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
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

    // A list that came out empty by mistake must not claim every route, as null does.
    [Fact]
    public async Task RouteKeys_NullOrEmpty_SelectsEveryRouteOrIsRefused()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message("billing.first"));
        await EnqueueCommittedAsync(harness, Message("billing.second"));
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher, options: new() { RouteKeys = null });
        var connection = await harness.DispatchConnectionAsync();

        await dispatcher.DispatchNextAsync(connection, Token);
        await dispatcher.DispatchNextAsync(connection, Token);

        Assert.Equal(
            (IEnumerable<string>)["billing.first", "billing.second"],
            publisher.Messages.Select(message => message.RouteKey).Order()
        );
        Assert.Throws<ArgumentException>("options", () => Selecting(harness, publisher));
    }

    [Fact]
    public async Task Dispatcher_SelectingAnotherRoute_PublishesWhileTheFirstRoutesPublisherIsBlocked()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message("first"), Message("second"));
        var blocked = new BlockedPublisher();
        var pending = Selecting(harness, blocked, "first")
            .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token);
        try
        {
            Assert.Equal(
                "first",
                (await blocked.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token)).RouteKey
            );
            var publisher = new RecordingPublisher();
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Selecting(harness, publisher, "second")
                    .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
                    .WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.Equal("second", Assert.Single(publisher.Messages).RouteKey);
        }
        finally
        {
            blocked.Release();
        }

        Assert.Equal(OutboxDispatchResult.Published, await pending);
    }

    [Fact]
    public async Task OutboxRetryDelay_FailedMessage_DefersItUntilTheDelayEnds()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var publisher = new RecordingPublisher { Failing = true };
        var dispatcher = harness.Dispatcher(
            publisher,
            options: new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.FromHours(1),
            }
        );
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        var backlog = await ReadAsync(harness, tx => harness.BacklogAsync(tx, Route));
        Assert.Equal((1L, 0L, 1L), (backlog.Pending, backlog.Eligible, backlog.Delayed));
        Assert.Null(backlog.OldestEligibleAge);

        publisher.Failing = false;
        await harness.SetAsync(
            harness.OutboxTable,
            message.MessageId,
            "available_at = @at",
            await harness.DatabaseNowAsync()
        );
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
    }

    // A policy can park a message with a delay past the last time a column holds.
    [Fact]
    public async Task OutboxRetryDelay_OfTheLongestTimeSpan_IsRecordedAndDefersTheMessage()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        var dispatcher = harness.Dispatcher(
            new RecordingPublisher { Failing = true },
            new OutboxPolicy<TStore>(_ => new FailureDecision.RetryAfter(
                TimeSpan.MaxValue,
                "billing.parked"
            ))
        );
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "failure_count = 1 AND last_failure_code = 'billing.parked' AND dead_lettered_at IS NULL AND lease_token IS NULL"
            )
        );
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

    // Dispatches the one queued message, whose failure cannot be recorded, and checks that the
    // error names it and that its committed claim stays as it was.
    private static async Task<OutboxFailureAccountingException> UnconfirmedAsync(
        StorageHarness<TStore> harness,
        OutgoingMessage message,
        RecordingPublisher publisher,
        OutboxPolicy<TStore>? failurePolicy
    )
    {
        var failure = await Assert.ThrowsAsync<OutboxFailureAccountingException>(async () =>
            await harness
                .Dispatcher(publisher, failurePolicy)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        Assert.Equal(message.MessageId, failure.MessageId);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "lease_token IS NOT NULL AND attempts = 1 AND revision = 1 AND failure_count = 0 AND last_failure_code IS NULL AND dead_lettered_at IS NULL"
            )
        );
        return failure;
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
                RouteKeys = routeKeys,
            }
        );

    // The refusal RefuseWritesUnlessAsync installed, by the name each driver reports it with.
    private static void AssertRefusedWrite(Exception? failure) =>
        Assert.Contains(
            "refused_writes",
            Assert.IsAssignableFrom<DbException>(failure).Message,
            StringComparison.Ordinal
        );
}
