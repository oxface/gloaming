using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// The arguments every store of a database package refuses before it uses the caller's transaction, so
// a refused call leaves that transaction usable: on PostgreSQL a failed statement would abort it.
// These cases need no database: nobody opens the harness, and the transaction throws when a store
// uses it.
public abstract class ArgumentBehaviour<TStore>(
    StorageHarness<TStore> unopened,
    DbTransaction untouchable
) : StorageSuite<TStore>
{
    // Keys and codes outside the shared rule (MessagingStorageRules.AdmitKey and
    // MessagingFailureRules.AdmitCode), by name, so the theory data stays well-formed text.
    private static readonly Dictionary<string, (string Key, string Code)> RefusedText = new()
    {
        ["trailing space"] = ("orders ", "billing.failed "),
        ["NUL"] = ("ord\0ers", "billing\0failed"),
        ["unpaired surrogate"] = ("ord\ud800ers", "billing\udc00failed"),
        ["too long"] = (new string('k', 257), new string('c', 129)),
        ["blank"] = ("  ", "  "),
    };

    [Theory]
    [InlineData("trailing space")]
    [InlineData("NUL")]
    [InlineData("unpaired surrogate")]
    [InlineData("too long")]
    [InlineData("blank")]
    public async Task KeyOrFailureCode_OutsideTheSharedRule_IsRejectedBeforeUsingTheTransaction(
        string refused
    )
    {
        var (key, code) = RefusedText[refused];
        var id = Guid.NewGuid();
        var cutoff = DateTimeOffset.UnixEpoch;
        var outgoing = unopened.OutboxDeadLetters;
        var incoming = unopened.InboxDeadLetters;
        (string Parameter, Func<Task> Call)[] calls =
        [
            ("routeKey", () => unopened.PendingAsync(untouchable, key)),
            ("routeKey", () => unopened.DeleteCompletedAsync(untouchable, key, cutoff)),
            ("routeKey", () => outgoing.ListAsync(untouchable, key, new(), Token)),
            ("routeKey", () => outgoing.GetAsync(untouchable, key, id, Token)),
            ("routeKey", () => outgoing.RedriveAsync(untouchable, key, id, 1, Token)),
            ("routeKey", () => outgoing.DiscardAsync(untouchable, key, id, 1, Token)),
            ("failureCode", () =>
                outgoing.ListAsync(untouchable, Route, new() { FailureCode = code }, Token)
            ),
            ("subscriptionKey", () =>
                unopened.Inbox.ReceiveAsync(untouchable, key, Incoming(), Token)
            ),
            ("subscriptionKey", () =>
                unopened
                    .Processor()
                    .ProcessAsync(
                        untouchable,
                        key,
                        new RecordingHandler<TStore>(),
                        batchSize: 1,
                        Token
                    )
            ),
            ("subscriptionKey", () =>
                unopened.DeleteProcessedAsync(untouchable, key, Producer, cutoff)
            ),
            ("producerKey", () =>
                unopened.DeleteProcessedAsync(untouchable, Subscription, key, cutoff)
            ),
            ("subscriptionKey", () => incoming.ListAsync(untouchable, key, Producer, new(), Token)),
            ("producerKey", () => incoming.GetAsync(untouchable, Subscription, key, id, Token)),
            ("producerKey", () =>
                incoming.RedriveAsync(untouchable, Subscription, key, id, id, 1, Token)
            ),
            ("subscriptionKey", () =>
                incoming.DiscardAsync(untouchable, key, Producer, id, id, 1, Token)
            ),
            ("producerKey", () =>
                incoming.DiscardAsync(untouchable, Subscription, key, id, id, 1, Token)
            ),
            ("failureCode", () =>
                incoming.ListAsync(
                    untouchable,
                    Subscription,
                    Producer,
                    new() { FailureCode = code },
                    Token
                )
            ),
        ];

        foreach (var (parameter, call) in calls)
            Assert.Equal(
                parameter,
                (await Assert.ThrowsAnyAsync<ArgumentException>(call)).ParamName
            );
    }

    // An empty message or receipt ID names nothing, and no retained revision is negative.
    [Fact]
    public async Task DeadLetterCall_WithAnInvalidArgument_IsRejectedBeforeUsingTheTransaction()
    {
        var id = Guid.NewGuid();
        var none = Guid.Empty;
        var outgoing = unopened.OutboxDeadLetters;
        var incoming = unopened.InboxDeadLetters;
        (string Parameter, Func<Task> Call)[] calls =
        [
            ("messageId", () => outgoing.GetAsync(untouchable, Route, none, Token)),
            ("messageId", () => outgoing.RedriveAsync(untouchable, Route, none, 0, Token)),
            ("expectedRevision", () => outgoing.RedriveAsync(untouchable, Route, id, -1, Token)),
            ("messageId", () => outgoing.DiscardAsync(untouchable, Route, none, 0, Token)),
            ("expectedRevision", () => outgoing.DiscardAsync(untouchable, Route, id, -1, Token)),
            ("messageId", () =>
                incoming.GetAsync(untouchable, Subscription, Producer, none, Token)
            ),
            ("messageId", () =>
                incoming.RedriveAsync(untouchable, Subscription, Producer, none, id, 0, Token)
            ),
            ("expectedReceiptId", () =>
                incoming.RedriveAsync(untouchable, Subscription, Producer, id, none, 0, Token)
            ),
            ("expectedRevision", () =>
                incoming.RedriveAsync(untouchable, Subscription, Producer, id, id, -1, Token)
            ),
            ("messageId", () =>
                incoming.DiscardAsync(untouchable, Subscription, Producer, none, id, 0, Token)
            ),
            ("expectedReceiptId", () =>
                incoming.DiscardAsync(untouchable, Subscription, Producer, id, none, 0, Token)
            ),
            ("expectedRevision", () =>
                incoming.DiscardAsync(untouchable, Subscription, Producer, id, id, -1, Token)
            ),
        ];

        foreach (var (parameter, call) in calls)
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameter, call);
    }

    [Fact]
    public async Task Enqueue_WithoutATransaction_IsRejected() =>
        await Assert.ThrowsAsync<ArgumentNullException>("transaction", () =>
            unopened.Outbox.EnqueueAsync(null!, Message(), Token)
        );

    // The rule itself is StorageRulesTests'.
    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task RetentionBatchSize_OfZeroOrOneThousandAndOne_IsRejectedBeforeUsingTheTransaction(
        int size
    )
    {
        var cutoff = DateTimeOffset.UnixEpoch;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("batchSize", () =>
            unopened.DeleteCompletedAsync(untouchable, Route, cutoff, size)
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("batchSize", () =>
            unopened.DeleteProcessedAsync(
                untouchable,
                Subscription,
                Producer,
                cutoff,
                batchSize: size
            )
        );
    }

    [Fact]
    public void PayloadBudget_OfZero_IsRejectedOnConstructionAndRegistration()
    {
        var services = new ServiceCollection();
        foreach (
            var call in new Action[]
            {
                () => unopened.BudgetedOutbox(0),
                () => unopened.BudgetedInbox(0),
                () => unopened.RegisterOutbox(services, 0),
                () => unopened.RegisterInbox(services, 0),
            }
        )
            Assert.Throws<ArgumentOutOfRangeException>("maxPayloadBytes", call);

        Assert.Empty(services);
    }

    [Fact]
    public void ProcessorRetryDelay_Negative_IsRejectedOnConstruction() =>
        Assert.Throws<ArgumentOutOfRangeException>("retryDelay", () =>
            unopened.Processor(retryDelay: TimeSpan.FromTicks(-1))
        );

    // The rule itself is StorageRulesTests'.
    [Fact]
    public void DispatchOptions_WithAZeroLease_AreRejectedForADispatcher() =>
        Assert.Throws<ArgumentOutOfRangeException>("options", () =>
            unopened.Dispatcher(
                new RecordingPublisher(),
                options: new() { LeaseDuration = TimeSpan.Zero }
            )
        );
}
