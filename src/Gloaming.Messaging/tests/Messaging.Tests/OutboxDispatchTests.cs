using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Transactions;
using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.Tests;

// The sequence of a dispatch: which publications overlap, what each transaction writes, and what the
// caller learns. The dispatcher is the shipped sequence, which every database runs, over storage
// steps without a database, so that a test can act between any two steps. Messages are named after
// their order in the queue.
[Collection(typeof(AttemptsOutsideInstrumentationTests))]
public sealed class OutboxDispatchTests
{
    private const string Trace = "00-12345678901234567890123456789012-1234567890123456-01";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Dispatch_OfAcceptedMessages_OverlapsItsPublicationsInClaimOrderAndCommitsTwice()
    {
        var storage = new Storage("a", "b", "c", "d");
        var started = new List<string>();
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // No publication ends before the third has started.
        storage.OnPublish = async (name, token) =>
        {
            started.Add(name);
            if (started.Count == 3)
                together.SetResult();

            await together.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        };

        var result = await storage.DispatchAsync(3, Token);

        Assert.Equal(new OutboxDispatchResult(3, 0, 0), result);
        Assert.Equal(3, result.Claimed);
        Assert.Equal(["a", "b", "c"], started);
        Assert.Equal(
            [
                "claim a",
                "claim b",
                "claim c",
                "commit",
                "complete a",
                "complete b",
                "complete c",
                "commit",
            ],
            storage.Steps
        );
    }

    [Fact]
    public async Task Dispatch_WhenNothingIsEligible_ReturnsNoMessagesAfterOneCommit()
    {
        var storage = new Storage();

        var result = await storage.DispatchAsync(10, Token);

        Assert.Equal(0, result.Claimed);
        Assert.Equal(["commit"], storage.Steps);
    }

    // Failures commit after the completions and apart from them. The policy sees only what the
    // publisher refused, each message with its own counts.
    [Fact]
    public async Task Dispatch_WithEveryOutcome_CountsEachAndRecordsFailuresAfterTheCompletions()
    {
        var storage = new Storage("accepted", "refused", "unreadable", "taken", "refused-taken")
        {
            Taken = ["taken", "refused-taken"],
        };
        storage.OnPublish = (name, _) =>
            name.StartsWith("refused", StringComparison.Ordinal)
                ? Task.FromException(new IOException(name))
                : Task.CompletedTask;
        List<(string Name, string Failure, long Count)> asked = [];
        storage.Policy = failure =>
        {
            asked.Add(
                (failure.Message.MessageName, failure.Exception.Message, failure.FailureCount)
            );
            return new FailureDecision.DeadLetter("refused");
        };

        var result = await storage.DispatchAsync(10, Token);

        Assert.Equal(new OutboxDispatchResult(1, 2, 2), result);
        Assert.Equal([("refused", "refused", 2L), ("refused-taken", "refused-taken", 5L)], asked);
        // The policy decides in claim order, and the failures are written in the order of the IDs.
        (string Name, string Code)[] failures =
        [
            ("refused", "refused"),
            ("unreadable", "materialization-failed"),
            ("refused-taken", "refused"),
        ];
        Assert.Equal(
            [
                "complete accepted",
                "complete taken",
                "commit",
                .. failures
                    .OrderBy(failure => storage.Id(failure.Name))
                    .Select(failure => $"fail {failure.Name}: {failure.Code}"),
                "commit",
            ],
            storage.StepsAfterTheClaim
        );
    }

    [Fact]
    public async Task Dispatch_WhoseCompletionIsRefused_NamesTheAcceptedAndStillRecordsTheFailure()
    {
        var refusal = new IOException("connection lost");
        var storage = new Storage("a", "refused", "b")
        {
            OnStep = step =>
                step == "complete b" ? Task.FromException(refusal) : Task.CompletedTask,
        };
        storage.OnPublish = Refusing("refused");

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(10, Token)
        );

        Assert.Equal(new OutboxDispatchResult(0, 1, 0), failure.Confirmed);
        Assert.Equal(
            [storage.Id("a"), storage.Id("b")],
            failure.CompletionFailures.Select(message => message.MessageId)
        );
        Assert.All(failure.CompletionFailures, message =>
            Assert.Same(refusal, message.InnerException)
        );
        Assert.Empty(failure.AccountingFailures);
        Assert.Equal(
            ["complete a", "complete b", "roll back", "fail refused: publication-failed", "commit"],
            storage.StepsAfterTheClaim
        );
    }

    [Fact]
    public async Task Dispatch_WhoseFailureRecordIsRefused_NamesEveryFailedMessageAndKeepsTheCompletion()
    {
        var refusal = new IOException("connection lost");
        int records = 0;
        // The second record is refused, so that one is written and then not committed.
        var storage = new Storage("unreadable", "refused", "a")
        {
            OnStep = step =>
                step.StartsWith("fail", StringComparison.Ordinal) && ++records == 2
                    ? Task.FromException(refusal)
                    : Task.CompletedTask,
        };
        storage.OnPublish = Refusing("refused");

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(10, Token)
        );

        Assert.Equal(new OutboxDispatchResult(1, 0, 0), failure.Confirmed);
        Assert.Empty(failure.CompletionFailures);
        Assert.Equal(
            [(storage.Id("unreadable"), true), (storage.Id("refused"), false)],
            failure.AccountingFailures.Select(message =>
                (message.MessageId, message.RetainedEnvelopeUnreadable)
            )
        );
        Assert.All(failure.AccountingFailures, message =>
            Assert.Same(refusal, message.AccountingFailure)
        );
        Assert.IsType<IOException>(failure.AccountingFailures[1].PublicationFailure);
    }

    [Fact]
    public async Task Dispatch_WhosePolicyThrowsForOneMessage_RecordsTheOthers()
    {
        var thrown = new InvalidOperationException("cannot classify");
        var storage = new Storage("odd", "refused", "a")
        {
            Policy = failure =>
                failure.Message.MessageName == "odd"
                    ? throw thrown
                    : new FailureDecision.RetryAfter(TimeSpan.Zero, "again"),
        };
        storage.OnPublish = Refusing("odd", "refused");

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(10, Token)
        );

        Assert.Equal(new OutboxDispatchResult(1, 1, 0), failure.Confirmed);
        var unaccounted = Assert.Single(failure.AccountingFailures);
        Assert.Equal(storage.Id("odd"), unaccounted.MessageId);
        Assert.Same(thrown, unaccounted.AccountingFailure);
        Assert.Equal(
            ["complete a", "commit", "fail refused: again", "commit"],
            storage.StepsAfterTheClaim
        );
    }

    // What has an outcome is recorded without the caller's token; a cancelled publication leaves its
    // claim to expire.
    [Fact]
    public async Task Dispatch_CancelledDuringPublication_RecordsWhatEndedAndLeavesTheRestClaimed()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var probe = new MessagingTelemetryProbe();
        var storage = new Storage("accepted", "refused", "cancelled", "cancels");
        storage.OnPublish = async (name, token) =>
        {
            if (name == "refused")
                throw new IOException(name);

            if (name == "cancelled")
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (name == "cancels")
                await caller.CancelAsync();
        };

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            storage.DispatchAsync(10, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(
            ["accepted", "cancels", "refused"],
            storage.Recorded.Order(StringComparer.Ordinal)
        );
        var interrupted = Assert.Single(probe.Spans, span =>
            storage.Id("cancelled").ToString().Equals(span.GetTagItem("messaging.message.id"))
        );
        Assert.Equal("cancelled", interrupted.GetTagItem("gloaming.messaging.result"));
    }

    // The cancellation keeps what the publisher threw, so the caller can see what its driver reported.
    [Fact]
    public async Task Dispatch_CancelledAsThePublisherFails_ThrowsTheCancellationWithThatFailure()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var driver = new CancellationTokenSource();
        await driver.CancelAsync();
        var reported = new OperationCanceledException("the driver gave up", driver.Token);
        var storage = new Storage("cancels")
        {
            OnPublish = async (_, _) =>
            {
                await caller.CancelAsync();
                throw reported;
            },
        };

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            storage.DispatchAsync(1, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(reported, cancelled.InnerException);
        Assert.Empty(storage.StepsAfterTheClaim);
    }

    [Fact]
    public async Task Dispatch_CancelledWhileItStarts_OffersNoFurtherMessageToThePublisher()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage("cancels", "later");
        storage.OnPublish = (_, _) =>
        {
            caller.Cancel();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            storage.DispatchAsync(10, caller.Token)
        );

        Assert.Equal(["cancels"], storage.Offered);
        Assert.Equal(["complete cancels", "commit"], storage.StepsAfterTheClaim);
    }

    [Fact]
    public async Task Dispatch_CancelledAfterEveryMessageEnded_ReturnsTheResult()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage("a", "cancels");
        storage.OnPublish = (name, _) =>
            name == "cancels" ? caller.CancelAsync() : Task.CompletedTask;

        Assert.Equal(
            new OutboxDispatchResult(2, 0, 0),
            await storage.DispatchAsync(2, caller.Token)
        );
    }

    [Fact]
    public async Task Dispatch_CancelledWithACompletionRefused_ReportsTheUnconfirmedOutcome()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage("accepted", "cancelled")
        {
            OnStep = step =>
                step == "complete accepted"
                    ? Task.FromException(new IOException())
                    : Task.CompletedTask,
        };
        storage.OnPublish = async (name, token) =>
        {
            if (name == "cancelled")
            {
                await caller.CancelAsync();
                token.ThrowIfCancellationRequested();
            }
        };

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(10, caller.Token)
        );

        Assert.Equal(storage.Id("accepted"), Assert.Single(failure.CompletionFailures).MessageId);
        Assert.Empty(failure.AccountingFailures);
        Assert.Equal(0, failure.Confirmed.Claimed);
    }

    // At three quarters of the lease the outcomes known by then are recorded, so a publisher that
    // ignores its token puts only its own message at risk of a second publication.
    [Fact]
    public async Task Dispatch_WithAPublisherThatIgnoresTheDeadline_RecordsTheOthersFirst()
    {
        var clock = new FakeTimeProvider();
        var storage = new Storage("accepted", "obedient", "deaf") { Clock = clock };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        storage.OnPublish = (name, token) =>
            name switch
            {
                "obedient" => Task.Delay(Timeout.InfiniteTimeSpan, token),
                "deaf" => release.Task,
                _ => Task.CompletedTask,
            };
        storage.OnStep = step =>
        {
            if (step == "complete accepted")
                completed.SetResult();

            return Task.CompletedTask;
        };
        Exception? charged = null;
        storage.Policy = failure =>
        {
            charged = failure.Exception;
            return new FailureDecision.RetryAfter(TimeSpan.Zero, "slow");
        };

        var dispatch = storage.DispatchAsync(10, Token);
        Assert.False(completed.Task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(45));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.False(dispatch.IsCompleted);
        release.SetResult();

        Assert.Equal(
            new OutboxDispatchResult(2, 1, 0),
            await dispatch.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.IsType<TimeoutException>(charged);
    }

    // One clock measures the claim and times the rest.
    [Fact]
    public async Task Publication_AfterASlowClaim_IsCancelledAtThreeQuartersOfTheLease()
    {
        var clock = new FakeTimeProvider();
        var storage = new Storage("slow")
        {
            Clock = clock,
            OnStep = step =>
            {
                if (step == "claim slow")
                    clock.Advance(TimeSpan.FromSeconds(5));

                return Task.CompletedTask;
            },
        };
        var offered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        storage.OnPublish = (_, token) =>
        {
            offered.SetResult(token);
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };

        var dispatch = storage.DispatchAsync(1, Token);
        var deadline = await offered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        clock.Advance(TimeSpan.FromSeconds(39.9));
        Assert.False(deadline.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(0.1));
        Assert.True(deadline.IsCancellationRequested);

        await dispatch.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(["slow"], storage.Recorded);
    }

    [Fact]
    public async Task Publication_AfterAClaimThatOutlastedItsTime_IsOfferedACancelledToken()
    {
        var clock = new FakeTimeProvider();
        var storage = new Storage("slow")
        {
            Clock = clock,
            OnStep = step =>
            {
                if (step == "claim slow")
                    clock.Advance(TimeSpan.FromSeconds(50));

                return Task.CompletedTask;
            },
        };
        bool cancelled = false;
        storage.OnPublish = (_, token) =>
        {
            cancelled = token.IsCancellationRequested;
            return Task.FromCanceled(token);
        };

        await storage.DispatchAsync(1, Token).WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.True(cancelled);
        Assert.Equal(["slow"], storage.Recorded);
    }

    // How a publisher that uses a database can report the statement that the deadline cancelled.
    public static TheoryData<Exception> CancelledPublications =>
        [
            new StatementFailure(),
            new IOException("The save failed.", new StatementFailure()),
            new OperationCanceledException(),
        ];

    public static TheoryData<Exception> OtherFailures =>
        [new IOException("refused"), new InvalidOperationException("the publisher's own")];

    [Theory]
    [MemberData(nameof(CancelledPublications))]
    public async Task Publication_CancelledAtTheDeadline_ReachesThePolicyAsATimeout(
        Exception failure
    )
    {
        var timedOut = Assert.IsType<TimeoutException>(await ChargedAsync(failure, late: true));

        Assert.Same(failure, timedOut.InnerException);
    }

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task OtherFailure_AfterTheDeadline_ReachesThePolicyUnchanged(Exception failure) =>
        Assert.Same(failure, await ChargedAsync(failure, late: true));

    [Theory]
    [MemberData(nameof(CancelledPublications))]
    public async Task Failure_BeforeTheDeadline_ReachesThePolicyUnchanged(Exception failure) =>
        Assert.Same(failure, await ChargedAsync(failure, late: false));

    [Fact]
    public async Task Publication_CancelledByTheCallerAfterTheDeadline_ThrowsTheCallersCancellation()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var clock = new FakeTimeProvider();
        var failure = new StatementFailure();
        var storage = new Storage("slow")
        {
            Clock = clock,
            OnPublish = async (_, _) =>
            {
                clock.Advance(TimeSpan.FromSeconds(45));
                await caller.CancelAsync();
                throw failure;
            },
        };

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            storage.DispatchAsync(1, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
        Assert.Empty(storage.Recorded);
    }

    // Also when the policy fails, so that the supervisor reads the exception that the policy got.
    [Fact]
    public async Task Publication_CancelledAtTheDeadlineAndNotAccounted_IsReportedAsATimeout()
    {
        var clock = new FakeTimeProvider();
        var failure = new StatementFailure();
        var storage = new Storage("slow")
        {
            Clock = clock,
            OnPublish = (_, _) =>
            {
                clock.Advance(TimeSpan.FromSeconds(45));
                return Task.FromException(failure);
            },
            Policy = _ => throw new IOException("the policy's own"),
        };

        var unconfirmed = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(1, Token)
        );

        var unaccounted = Assert.Single(unconfirmed.AccountingFailures);
        var timedOut = Assert.IsType<TimeoutException>(unaccounted.PublicationFailure);
        Assert.Same(failure, timedOut.InnerException);
    }

    // The caller cancels at each point where the publisher's failure is thrown on its way to the
    // outcome. Either order is right, the failure first or the cancellation first, and nothing else is:
    // a late failure never reaches the policy as the driver threw it, an early one never as a timeout.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publication_CancelledByTheCallerAsItsFailureIsHandled_IsChargedOrCancelled(
        bool late
    )
    {
        int charges = 0;
        int cancellations = 0;
        for (int point = 1; await FailAsync(point); point++) { }

        Assert.NotEqual(0, charges);
        Assert.NotEqual(0, cancellations);

        // Whether the failure was thrown that often.
        async Task<bool> FailAsync(int point)
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var clock = new FakeTimeProvider();
            var failure = new StatementFailure();
            Exception? charged = null;
            int thrown = 0;
            var storage = new Storage("slow")
            {
                Clock = clock,
                OnPublish = (_, _) =>
                {
                    clock.Advance(TimeSpan.FromSeconds(late ? 45 : 44));
                    return Task.FromException(failure);
                },
                Policy = failed =>
                {
                    charged = failed.Exception;
                    return new FailureDecision.RetryAfter(TimeSpan.Zero, "slow");
                },
            };
            AppDomain.CurrentDomain.FirstChanceException += CancelAtThePoint;
            Exception? ended;
            try
            {
                ended = await Record.ExceptionAsync(() => storage.DispatchAsync(1, caller.Token));
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= CancelAtThePoint;
            }

            if (ended is null)
            {
                charges++;
                Assert.Same(
                    failure,
                    late ? Assert.IsType<TimeoutException>(charged).InnerException : charged
                );
                Assert.Equal(["slow"], storage.Recorded);
            }
            else
            {
                cancellations++;
                var cancelled = Assert.IsType<OperationCanceledException>(ended);
                Assert.Equal(caller.Token, cancelled.CancellationToken);
                Assert.Same(failure, cancelled.InnerException);
                Assert.Null(charged);
                Assert.Empty(storage.Recorded);
            }

            return thrown >= point;

            void CancelAtThePoint(object? sender, FirstChanceExceptionEventArgs raised)
            {
                if (ReferenceEquals(raised.Exception, failure) && ++thrown == point)
                    caller.Cancel();
            }
        }
    }

    // The caller's token is cancelled before the deadline's, which is linked to it, so a publisher that
    // watches the caller's can fail between the two.
    [Fact]
    public async Task Publication_FailingBeforeTheCallersCancellationReachesItsToken_IsCancelled()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new StatementFailure();
        bool? reached = null;
        var storage = new Storage("watching")
        {
            OnPublish = (_, token) =>
            {
                var ended = new TaskCompletionSource();
                caller.Token.Register(() =>
                {
                    reached = token.IsCancellationRequested;
                    ended.SetException(failure);
                });
                return ended.Task;
            },
        };

        var dispatch = storage.DispatchAsync(1, caller.Token);
        await caller.CancelAsync();
        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() => dispatch);

        Assert.False(reached);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
        Assert.Empty(storage.Recorded);
    }

    // What the policy receives when the publisher fails with the exception, at the deadline or just
    // before it.
    private static async Task<Exception?> ChargedAsync(Exception failure, bool late)
    {
        Exception? charged = null;
        var clock = new FakeTimeProvider();
        var storage = new Storage("slow")
        {
            Clock = clock,
            OnPublish = (_, token) =>
            {
                clock.Advance(TimeSpan.FromSeconds(late ? 45 : 44));
                Assert.Equal(late, token.IsCancellationRequested);
                return Task.FromException(failure);
            },
            Policy = failed =>
            {
                charged = failed.Exception;
                return new FailureDecision.RetryAfter(TimeSpan.Zero, "slow");
            },
        };

        Assert.Equal(new OutboxDispatchResult(0, 1, 0), await storage.DispatchAsync(1, Token));

        return charged;
    }

    // The longest lease that the options admit.
    [Fact]
    public async Task Publication_UnderAThirtyDayLease_IsCancelledAtThreeQuartersOfTheLease()
    {
        var clock = new FakeTimeProvider();
        var storage = new Storage("slow") { Clock = clock, Lease = TimeSpan.FromDays(30) };
        var offered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        storage.OnPublish = (_, token) =>
        {
            offered.SetResult(token);
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };

        var dispatch = storage.DispatchAsync(1, Token);
        var deadline = await offered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        clock.Advance(TimeSpan.FromDays(22.5) - TimeSpan.FromSeconds(1));
        Assert.False(deadline.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(deadline.IsCancellationRequested);

        await dispatch.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(["slow"], storage.Recorded);
    }

    // A telemetry listener of the host can throw before the publisher gets the message. The message
    // then has no outcome and stays claimed, while the outcomes of the others are recorded, also of
    // one that ends after the deadline.
    [Fact]
    public async Task Dispatch_WhoseAttemptFaultsBeforeItsOffer_RecordsTheOthersAndThrowsTheFault()
    {
        var fault = new IOException("sampler");
        var clock = new FakeTimeProvider();
        var storage = new Storage("a", "faulty", "slow") { Clock = clock };
        using var listener = FaultingListener(storage.Id("faulty"), fault);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        storage.OnPublish = (name, _) => name == "slow" ? release.Task : Task.CompletedTask;
        storage.OnStep = step =>
        {
            if (step == "complete a")
                completed.SetResult();

            return Task.CompletedTask;
        };

        var dispatch = storage.DispatchAsync(10, Token);
        clock.Advance(TimeSpan.FromSeconds(45));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        release.SetResult();

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<IOException>(() =>
                dispatch.WaitAsync(TimeSpan.FromSeconds(10), Token)
            )
        );
        Assert.Equal(["a", "slow"], storage.Offered);
        Assert.Equal(
            ["complete a", "commit", "complete slow", "commit"],
            storage.StepsAfterTheClaim
        );
    }

    [Fact]
    public async Task Dispatch_WithAFaultAndACompletionRefused_ReportsTheUnconfirmedOutcome()
    {
        var storage = new Storage("a", "faulty")
        {
            OnStep = step =>
                step == "complete a" ? Task.FromException(new IOException()) : Task.CompletedTask,
        };
        using var listener = FaultingListener(storage.Id("faulty"), new IOException("sampler"));

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(10, Token)
        );

        Assert.Equal(storage.Id("a"), Assert.Single(failure.CompletionFailures).MessageId);
        Assert.Equal(0, failure.Confirmed.Claimed);
    }

    // Neither the host's logger nor its span listener costs a message its outcome or hides which
    // outcomes are unconfirmed.
    [Theory]
    [InlineData("logger")]
    [InlineData("gloaming.messaging.outbox.dispatch")]
    [InlineData("gloaming.messaging.outbox.dispatch_batch")]
    public async Task Dispatch_WithARefusalAndADiagnosticFault_ReportsAllUnconfirmedCompletions(
        string source
    )
    {
        var storage = new Storage("a", "b", "refused")
        {
            Logger = source == "logger" ? new ThrowingLogger() : null,
            OnPublish = Refusing("refused"),
            OnStep = step =>
                step == "complete a" ? Task.FromException(new IOException()) : Task.CompletedTask,
        };
        using var listener = StopFaultingListener(source, new InvalidOperationException(source));

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(3, Token)
        );

        Assert.Equal(
            [storage.Id("a"), storage.Id("b")],
            failure.CompletionFailures.Select(message => message.MessageId)
        );
        Assert.Equal(new OutboxDispatchResult(0, 1, 0), failure.Confirmed);
        Assert.Equal(
            ["complete a", "roll back", "fail refused: publication-failed", "commit"],
            storage.StepsAfterTheClaim
        );
    }

    // The fault comes to the caller all the same, once every outcome is recorded, and before the
    // caller's own cancellation.
    [Theory]
    [InlineData("gloaming.messaging.outbox.dispatch")]
    [InlineData("gloaming.messaging.outbox.dispatch_batch")]
    public async Task Dispatch_WhoseSpanListenerThrows_RecordsEveryOutcomeAndThrowsTheFault(
        string span
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var fault = new InvalidOperationException(span);
        var storage = new Storage("interrupted", "a", "refused", "cancels");
        storage.OnPublish = (name, token) =>
            name switch
            {
                "interrupted" => Task.Delay(Timeout.InfiniteTimeSpan, token),
                "refused" => Task.FromException(new IOException(name)),
                "cancels" => caller.CancelAsync(),
                _ => Task.CompletedTask,
            };
        using var listener = StopFaultingListener(span, fault);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                storage.DispatchAsync(10, caller.Token)
            )
        );

        Assert.Equal(["a", "cancels", "refused"], storage.Recorded.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Dispatch_WithTwoDiagnosticFaults_ThrowsTheFirst()
    {
        var logger = new ThrowingLogger();
        var storage = new Storage("refused") { Logger = logger, OnPublish = Refusing("refused") };
        using var listener = StopFaultingListener(
            "gloaming.messaging.outbox.dispatch",
            new InvalidOperationException("listener")
        );

        Assert.Same(
            logger.Failure,
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                storage.DispatchAsync(1, Token)
            )
        );
    }

    // The sampler throws while the dispatch starts its publications, and the logger once it records the
    // failures: that of the unreadable row itself, or of the message behind the faulty one.
    [Theory]
    [InlineData("unreadable")]
    [InlineData("faulty")]
    public async Task Dispatch_WhoseLoggerThrowsAfterAnAttemptFault_ThrowsTheAttemptFault(
        string name
    )
    {
        var fault = new IOException("sampler");
        var logger = new ThrowingLogger();
        var storage = new Storage(name, "refused")
        {
            Logger = logger,
            OnPublish = Refusing("refused"),
        };
        using var listener = FaultingListener(storage.Id(name), fault);

        Assert.Same(
            fault,
            await Assert.ThrowsAnyAsync<Exception>(() => storage.DispatchAsync(2, Token))
        );

        Assert.True(logger.Thrown.Task.IsCompleted);
    }

    // The span of the batch: nothing is published, and the span ends all the same.
    [Fact]
    public async Task BatchSpan_WhoseListenerThrowsAtItsStart_IsEndedAndPreventsEveryPublication()
    {
        const string Span = "gloaming.messaging.outbox.dispatch_batch";
        var fault = new InvalidOperationException("listener");
        var storage = new Storage("a", "b");
        using var probe = new MessagingTelemetryProbe();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingInstrumentation.ActivitySourceName,
            Sample = (ref _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ => throw fault,
        };
        ActivitySource.AddActivityListener(listener);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                storage.DispatchAsync(2, Token)
            )
        );

        var batch = Assert.Single(probe.Spans);
        Assert.Equal(Span, batch.OperationName);
        Assert.Equal("dispatch", batch.GetTagItem("messaging.operation.name"));
        Assert.Equal(2, batch.GetTagItem("messaging.batch.message_count"));
        Assert.Empty(storage.Offered);
        Assert.Empty(storage.StepsAfterTheClaim);
    }

    [Fact]
    public async Task Dispatch_CancelledAfterAnAttemptFault_ThrowsTheFault()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var fault = new IOException("sampler");
        var storage = new Storage("faulty", "cancels", "later")
        {
            OnPublish = (_, _) => caller.CancelAsync(),
        };
        using var listener = FaultingListener(storage.Id("faulty"), fault);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<IOException>(() => storage.DispatchAsync(3, caller.Token))
        );

        Assert.Equal(["cancels"], storage.Recorded);
    }

    // The span of a message becomes current for its policy decision and again for its log entry, and
    // each time stops being it. A subscriber to Activity.CurrentChanged can throw at all four changes.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Dispatch_WhoseSpanFaultsAroundThePolicyOrTheLog_RecordsTheFailureAndThrowsTheFault(
        int faulty
    )
    {
        var fault = new IOException("subscriber");
        var logger = new ContextLogger<object>();
        var storage = new Storage("odd", "refused")
        {
            Logger = logger,
            OnPublish = Refusing("odd", "refused"),
        };
        List<string?> recording = [];
        storage.OnStep = step =>
        {
            if (step.StartsWith("fail", StringComparison.Ordinal))
                recording.Add(Activity.Current?.OperationName);

            return Task.CompletedTask;
        };
        using var probe = new MessagingTelemetryProbe();
        using var subscription = FaultAtChange(storage, "odd", faulty, fault);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<IOException>(() => storage.DispatchAsync(2, Token))
        );

        // Both records are written, in either order, and then committed.
        Assert.Equal(
            ["fail odd: publication-failed", "fail refused: publication-failed"],
            storage.StepsAfterTheClaim.SkipLast(1).Order(StringComparer.Ordinal)
        );
        Assert.Equal("commit", storage.StepsAfterTheClaim.Last());
        // The driver's spans for the records belong to the batch, not to a message.
        Assert.Equal(Enumerable.Repeat("gloaming.messaging.outbox.dispatch_batch", 2), recording);
        Assert.Equal(2, logger.Errors.Count);
    }

    // The span stops being current after the entry that the logger refused.
    [Fact]
    public async Task Dispatch_WhoseLoggerThrowsBeforeItsSpanFaults_ThrowsTheFaultOfTheLogger()
    {
        var logger = new ThrowingLogger();
        var storage = new Storage("odd") { Logger = logger, OnPublish = Refusing("odd") };
        using var probe = new MessagingTelemetryProbe();
        using var subscription = FaultAtChange(storage, "odd", 4, new IOException("subscriber"));

        Assert.Same(
            logger.Failure,
            await Assert.ThrowsAnyAsync<Exception>(() => storage.DispatchAsync(2, Token))
        );
    }

    [Fact]
    public async Task Dispatch_WhosePolicyThrowsBeforeItsSpanFaults_ReportsTheErrorOfThePolicy()
    {
        var error = new InvalidOperationException("cannot classify");
        var storage = new Storage("odd") { OnPublish = Refusing("odd"), Policy = _ => throw error };
        using var probe = new MessagingTelemetryProbe();
        using var subscription = FaultAtChange(storage, "odd", 2, new IOException("subscriber"));

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(2, Token)
        );

        Assert.Same(error, Assert.Single(failure.AccountingFailures).AccountingFailure);
    }

    [Fact]
    public async Task Dispatch_WithAPolicyErrorAndASpanFault_RecordsTheOtherFailure()
    {
        var storage = new Storage("odd", "refused")
        {
            OnPublish = Refusing("odd", "refused"),
            Policy = failure =>
                failure.Message.MessageName == "odd"
                    ? throw new InvalidOperationException("cannot classify")
                    : new FailureDecision.DeadLetter("refused"),
        };
        using var listener = StopFaultingListener(
            "gloaming.messaging.outbox.dispatch",
            new IOException("listener")
        );

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(2, Token)
        );

        Assert.Equal(storage.Id("odd"), Assert.Single(failure.AccountingFailures).MessageId);
        Assert.Equal(new OutboxDispatchResult(0, 1, 0), failure.Confirmed);
        Assert.Equal(["fail refused: refused", "commit"], storage.StepsAfterTheClaim);
    }

    // The failure of an unreadable row is known before its attempt starts.
    [Fact]
    public async Task Dispatch_WhoseAttemptFaultsForAnUnreadableMessage_StillRecordsItsFailure()
    {
        var fault = new IOException("sampler");
        var storage = new Storage("unreadable");
        using var listener = FaultingListener(storage.Id("unreadable"), fault);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<IOException>(() => storage.DispatchAsync(1, Token))
        );

        Assert.Equal(
            ["fail unreadable: materialization-failed", "commit"],
            storage.StepsAfterTheClaim
        );
    }

    // The caller may dispose the publisher once the call has ended, so no call to it may still run.
    // The publication that ends last is recorded too.
    [Fact]
    public async Task Dispatch_WhoseLoggerThrowsAtTheDeadline_WaitsForTheRunningPublications()
    {
        var clock = new FakeTimeProvider();
        var logger = new ThrowingLogger();
        var storage = new Storage("refused", "slow") { Clock = clock, Logger = logger };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.OnPublish = (name, _) =>
            name == "slow" ? release.Task : Task.FromException(new IOException(name));

        var dispatch = storage.DispatchAsync(10, Token);
        clock.Advance(TimeSpan.FromSeconds(45));
        await logger.Thrown.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        // Time for a dispatch that doesn't wait to end.
        await Task.WhenAny(dispatch, Task.Delay(TimeSpan.FromMilliseconds(100), Token));
        bool ended = dispatch.IsCompleted;
        release.SetResult();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatch.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Same(logger.Failure, thrown);
        Assert.False(ended);
        Assert.Equal(
            ["fail refused: publication-failed", "commit", "complete slow", "commit"],
            storage.StepsAfterTheClaim
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_CancelledAroundItsCommit_PublishesNothing(bool committing)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage("a", "b")
        {
            OnStep = step =>
                step == (committing ? "commit" : "claim b")
                    ? caller.CancelAsync()
                    : Task.CompletedTask,
        };

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            storage.DispatchAsync(2, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(["claim a", "claim b", committing ? "commit" : "roll back"], storage.Steps);
        Assert.Empty(storage.Offered);
    }

    [Fact]
    public async Task Claim_CancelledDuringAnEmptyCommit_ThrowsTheCallersCancellation()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage { OnStep = _ => caller.CancelAsync() };

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            storage.DispatchAsync(1, caller.Token)
        );

        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(["commit"], storage.Steps);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Dispatch_WhoseOutcomeCommitFails_NamesItsGroupAndCountsTheOther(int refused)
    {
        int commits = 0;
        var error = new IOException();
        var storage = new Storage("yes", "no")
        {
            OnPublish = Refusing("no"),
            OnStep = step =>
                step == "commit" && ++commits == refused
                    ? Task.FromException(error)
                    : Task.CompletedTask,
        };

        var failure = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(2, Token)
        );

        Assert.Same(error, failure.InnerException);
        Assert.Equal(3, commits);
        if (refused == 2)
        {
            Assert.Equal(new OutboxDispatchResult(0, 1, 0), failure.Confirmed);
            Assert.Equal(storage.Id("yes"), Assert.Single(failure.CompletionFailures).MessageId);
            Assert.Empty(failure.AccountingFailures);
        }
        else
        {
            Assert.Equal(new OutboxDispatchResult(1, 0, 0), failure.Confirmed);
            Assert.Equal(storage.Id("no"), Assert.Single(failure.AccountingFailures).MessageId);
            Assert.Empty(failure.CompletionFailures);
        }
    }

    [Fact]
    public async Task Claim_WhoseCommitFails_NamesEveryMessageInClaimOrderAndPublishesNothing()
    {
        var failure = new IOException("connection lost");
        var storage = new Storage("a", "b", "c", "d")
        {
            OnStep = step => step == "commit" ? Task.FromException(failure) : Task.CompletedTask,
        };

        var unconfirmed = await Assert.ThrowsAsync<OutboxClaimNotConfirmedException>(() =>
            storage.DispatchAsync(3, Token)
        );

        Assert.Same(failure, unconfirmed.InnerException);
        Assert.Equal([storage.Id("a"), storage.Id("b"), storage.Id("c")], unconfirmed.MessageIds);
        Assert.Equal(["claim a", "claim b", "claim c", "commit", "roll back"], storage.Steps);
        Assert.Empty(storage.Offered);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(MessagingStorageRules.MaxDispatchBatchSize + 1)]
    public async Task Dispatch_OfASizeOutsideTheLimits_ClaimsNothing(int batchSize)
    {
        var storage = new Storage("a");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            storage.DispatchAsync(batchSize, Token)
        );

        Assert.Empty(storage.Steps);
    }

    [Fact]
    public async Task Dispatch_UnderAnAmbientTransaction_ClaimsNothing()
    {
        var storage = new Storage("a");
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);

        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DispatchAsync(1, Token));

        Assert.Empty(storage.Steps);
    }

    // Each message has a span and metrics of its own, beside the others and under the span of the
    // batch. Its own span is current for its publisher call, its policy decision and its log entry.
    [Fact]
    public async Task Telemetry_ForMixedOutcomes_HasOneSpanForTheBatchAndOneForEachMessage()
    {
        using var probe = new MessagingTelemetryProbe();
        using var source = new ActivitySource("caller");
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = (ref _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        using var caller = source.StartActivity("caller")!;
        var current = new Dictionary<string, ActivitySpanId>();
        var logger = new ContextLogger<object>();
        var storage = new Storage("a", "refused", "unreadable", "b") { Logger = logger };
        storage.OnPublish = async (name, _) =>
        {
            current["publish " + name] = Activity.Current!.SpanId;
            await Task.Yield();
            if (name == "refused")
                throw new IOException(name);
        };
        storage.Policy = failure =>
        {
            current["decide " + failure.Message.MessageName] = Activity.Current!.SpanId;
            return new FailureDecision.RetryAfter(TimeSpan.Zero, "again");
        };

        await storage.DispatchAsync(10, Token);

        Assert.Same(caller, Activity.Current);
        var batch = Assert.Single(probe.Spans, span =>
            span.OperationName == "gloaming.messaging.outbox.dispatch_batch"
        );
        Assert.Equal(caller.SpanId, batch.ParentSpanId);
        Assert.Equal(ActivityKind.Internal, batch.Kind);
        Assert.Equal(4, batch.GetTagItem("messaging.batch.message_count"));
        Assert.Equal("dispatch", batch.GetTagItem("messaging.operation.name"));
        Assert.Equal([("dispatch", 4)], probe.BatchSizes);
        var messages = probe
            .Spans.Where(span => span != batch)
            .ToDictionary(span => storage.Name((string)span.GetTagItem("messaging.message.id")!));
        Assert.All(messages.Values, span => Assert.Equal(batch.SpanId, span.ParentSpanId));
        Assert.Equal(
            [
                ("a", "published", ActivityStatusCode.Ok),
                ("b", "published", ActivityStatusCode.Ok),
                ("refused", "failed", ActivityStatusCode.Error),
                ("unreadable", "failed", ActivityStatusCode.Error),
            ],
            messages
                .Select(span =>
                    (
                        span.Key,
                        (string)span.Value.GetTagItem("gloaming.messaging.result")!,
                        span.Value.Status
                    )
                )
                .Order()
        );
        Assert.Equal(
            ActivityContext.Parse(Trace, null).SpanId,
            Assert.Single(messages["a"].Links).Context.SpanId
        );
        Assert.Equal(messages["a"].SpanId, current["publish a"]);
        Assert.Equal(messages["b"].SpanId, current["publish b"]);
        Assert.Equal(messages["refused"].SpanId, current["publish refused"]);
        Assert.Equal(messages["refused"].SpanId, current["decide refused"]);
        // The error of an unreadable row can quote the stored value, so its entry carries none.
        Assert.Equal(
            [
                (messages["refused"].SpanId, typeof(IOException)),
                (messages["unreadable"].SpanId, null),
            ],
            logger.Errors.Select(entry => (entry.Context.SpanId, entry.Failure?.GetType()))
        );
        Assert.Equal(
            4,
            probe.Metrics.Count(metric => metric.Instrument == "gloaming.messaging.attempts")
        );
    }

    // The size asked for decides, not the number found, so a worker has the span of the batch always or
    // never. Without it, the span of the message is current while the outcome is written.
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Telemetry_ForOneMessage_HasASpanOfTheBatchOnlyWhenMoreWereAskedFor(
        int batchSize,
        bool refused
    )
    {
        using var probe = new MessagingTelemetryProbe();
        using var caller = new Activity("caller").Start();
        List<ActivitySpanId> writing = [];
        var storage = new Storage("a")
        {
            OnPublish = Refusing(refused ? "a" : ""),
            OnStep = step =>
            {
                if (step is not "claim a")
                    writing.Add(Activity.Current!.SpanId);

                return Task.CompletedTask;
            },
        };

        await storage.DispatchAsync(batchSize, Token);

        Assert.Same(caller, Activity.Current);
        var message = Assert.Single(probe.Spans, span =>
            span.OperationName == "gloaming.messaging.outbox.dispatch"
        );
        Assert.Equal(2, probe.Metrics.Count);
        if (batchSize == 1)
        {
            Assert.Single(probe.Spans);
            Assert.Empty(probe.BatchSizes);
            Assert.Equal(caller.SpanId, message.ParentSpanId);
            // The commit of the claim, then the outcome and its commit.
            Assert.Equal([caller.SpanId, message.SpanId, message.SpanId], writing);
            return;
        }

        var batch = Assert.Single(probe.Spans, span => span != message);
        Assert.Equal(1, batch.GetTagItem("messaging.batch.message_count"));
        Assert.Equal([("dispatch", 1)], probe.BatchSizes);
        Assert.Equal(caller.SpanId, batch.ParentSpanId);
        Assert.Equal(batch.SpanId, message.ParentSpanId);
        Assert.Equal([caller.SpanId, batch.SpanId, batch.SpanId], writing);
    }

    [Fact]
    public async Task Telemetry_WhenNothingIsClaimed_IsAbsent()
    {
        using var probe = new MessagingTelemetryProbe();

        await new Storage().DispatchAsync(10, Token);

        Assert.Empty(probe.Spans);
        Assert.Empty(probe.BatchSizes);
        Assert.Empty(probe.Metrics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatch_WithAnUnreadableMessage_LogsWhetherItIsDeadLettered(bool taken)
    {
        using var logs = new RecordingLogs();
        var storage = new Storage("unreadable")
        {
            Logger = logs.CreateLogger("dispatcher"),
            Taken = taken ? ["unreadable"] : [],
        };

        await storage.DispatchAsync(1, Token);

        Assert.Equal(!taken, Assert.Single(logs.Entries).Values["DeadLettered"]);
    }

    // An unconfirmed outcome is thrown and not logged; the dispatcher logs only what it returns.
    [Fact]
    public async Task Telemetry_ForAnUnconfirmedOutcome_MarksTheBatchAndLogsNothing()
    {
        using var probe = new MessagingTelemetryProbe();
        var logger = new ContextLogger<object>();
        var storage = new Storage("a", "refused")
        {
            Logger = logger,
            OnStep = step =>
                step == "commit" || step.StartsWith("claim", StringComparison.Ordinal)
                    ? Task.CompletedTask
                    : Task.FromException(new IOException()),
        };
        storage.OnPublish = Refusing("refused");

        await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(() =>
            storage.DispatchAsync(10, Token)
        );

        Assert.Empty(logger.Errors);
        Assert.Equal(3, probe.Spans.Count);
        Assert.All(probe.Spans, span => Assert.Equal(ActivityStatusCode.Error, span.Status));
        Assert.Equal(
            [
                typeof(OutboxCompletionException).FullName,
                typeof(OutboxFailureAccountingException).FullName,
                typeof(OutboxOutcomeNotConfirmedException).FullName,
            ],
            probe
                .Spans.Select(span => (string?)span.GetTagItem("error.type"))
                .Order(StringComparer.Ordinal)
        );
    }

    private static Func<string, CancellationToken, Task> Refusing(params string[] names) =>
        (name, _) =>
            names.Contains(name) ? Task.FromException(new IOException(name)) : Task.CompletedTask;

    // Fails where the attempt of one message starts, before the publisher gets it.
    private static ActivityListener FaultingListener(Guid messageId, Exception fault)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Tags?.Contains(new("messaging.message.id", messageId.ToString())) == true
                    ? throw fault
                    : ActivitySamplingResult.None,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    // Fails where a span of the given name ends.
    private static ActivityListener StopFaultingListener(string span, Exception fault)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == span)
                    throw fault;
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    // Fails at one change of the current activity to or from the span of a message, counted from the
    // first after its publication.
    private static Subscription FaultAtChange(
        Storage storage,
        string name,
        int faulty,
        Exception fault
    )
    {
        string id = storage.Id(name).ToString();
        int changes = 0;
        EventHandler<ActivityChangedEventArgs> subscriber = (_, change) =>
        {
            // Other tests change their current activity at the same time.
            if (
                storage.Offered.Contains(name)
                && (IsOfTheMessage(change.Previous) || IsOfTheMessage(change.Current))
                && ++changes == faulty
            )
                throw fault;
        };
        Activity.CurrentChanged += subscriber;
        return new(() => Activity.CurrentChanged -= subscriber);

        bool IsOfTheMessage(Activity? span) => id.Equals(span?.GetTagItem("messaging.message.id"));
    }

    private sealed class Subscription(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    private sealed class Store;

    private sealed class StatementFailure() : DbException("Operation cancelled by user.");

    private sealed class ThrowingLogger : ILogger
    {
        public InvalidOperationException Failure { get; } = new("logger");

        public TaskCompletionSource Thrown { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Thrown.SetResult();
            throw Failure;
        }
    }

    // A queue of named messages. It lists the steps, and runs a test's action inside each. A message
    // named "unreadable" forms no envelope. Each has one more earlier failure than the one before it.
    private sealed class Storage(params string[] names)
        : IMessagePublisher,
            IOutboxFailurePolicy<Store>
    {
        private readonly Dictionary<string, Guid> _ids = names.ToDictionary(
            name => name,
            _ => Guid.NewGuid()
        );

        public Queue<string> Queue { get; } = new(names);
        public IReadOnlyList<string> Taken { get; init; } = [];
        public Func<string, Task> OnStep { get; set; } = _ => Task.CompletedTask;
        public Func<string, CancellationToken, Task> OnPublish { get; set; } =
            (_, _) => Task.CompletedTask;
        public Func<OutboxFailure, FailureDecision>? Policy { get; set; }
        public ILogger? Logger { get; init; }
        public TimeProvider? Clock { get; init; }
        public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(1);
        public List<string> Steps { get; } = [];
        public List<string> Offered { get; } = [];

        public IEnumerable<string> StepsAfterTheClaim =>
            Steps.SkipWhile(step => step != "commit").Skip(1);

        // The messages with a recorded outcome.
        public IEnumerable<string> Recorded =>
            StepsAfterTheClaim
                .Where(step => step is not "commit")
                .Select(step => step.Split(' ')[1].TrimEnd(':'));

        public Guid Id(string name) => _ids[name];

        public string Name(string id) => Name(Guid.Parse(id));

        public string Name(Guid id) => _ids.Single(pair => pair.Value == id).Key;

        public Task<OutboxDispatchResult> DispatchAsync(int batchSize, CancellationToken caller) =>
            new Dispatcher(this).DispatchAsync(new UnusedConnection(), batchSize, caller);

        public async Task StepAsync(string step)
        {
            Steps.Add(step);
            await OnStep(step);
        }

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            Offered.Add(message.MessageName);
            return OnPublish(message.MessageName, cancellationToken);
        }

        public FailureDecision Decide(OutboxFailure failure) => Policy!(failure);
    }

    private sealed class Dispatcher(Storage storage)
        : OutboxDispatcher<Store>(
            storage,
            new() { LeaseDuration = storage.Lease, RetryDelay = TimeSpan.Zero },
            storage.Policy is null ? null : storage,
            storage.Logger,
            storage.Clock
        )
    {
        private int _claimed;

        protected override ValueTask<DbTransaction> BeginTransactionAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<DbTransaction>(new Transaction(storage));

        protected override async Task<IReadOnlyList<RetainedOutgoing>> ClaimAsync(
            DbTransaction transaction,
            Guid leaseToken,
            int batchSize,
            CancellationToken cancellationToken
        )
        {
            List<RetainedOutgoing> claimed = [];
            while (claimed.Count < batchSize && storage.Queue.TryDequeue(out string? name))
            {
                await storage.StepAsync("claim " + name);
                string payload = name == "unreadable" ? "{" : "{}";
                claimed.Add(
                    new(
                        storage.Id(name),
                        "orders",
                        name,
                        1,
                        payload,
                        null,
                        null,
                        null,
                        Trace,
                        null,
                        _claimed++,
                        0
                    )
                );
            }

            return claimed;
        }

        protected override async Task<IReadOnlySet<Guid>> CompleteAsync(
            DbTransaction transaction,
            IReadOnlyList<Guid> messageIds,
            Guid leaseToken
        )
        {
            foreach (var messageId in messageIds)
                await storage.StepAsync("complete " + storage.Name(messageId));

            return messageIds.Where(id => !storage.Taken.Contains(storage.Name(id))).ToHashSet();
        }

        protected override async Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            Guid messageId,
            Guid leaseToken,
            AccountedFailure failure
        )
        {
            string name = storage.Name(messageId);
            await storage.StepAsync($"fail {name}: {failure.Code}");
            return !storage.Taken.Contains(name);
        }
    }

    private sealed class Transaction(Storage storage) : DbTransaction
    {
        private bool _committed;

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection { get; } = new UnusedConnection();

        // A driver may act on a token that it gets, so the commit must get none.
        public override async Task CommitAsync(CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.CanBeCanceled);
            await storage.StepAsync("commit");
            _committed = true;
        }

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();

        public override ValueTask DisposeAsync()
        {
            if (!_committed)
                storage.Steps.Add("roll back");

            return base.DisposeAsync();
        }
    }
}
