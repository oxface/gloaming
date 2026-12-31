using System.Data.Common;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.StorageBehaviour;

// Each statement that a storage or scheduling operation runs with the caller's token. Many of them run
// where no other session can make them wait, so the database fails them itself, after the caller
// cancelled. A workflow's statements are in the workflow suite. The parameter has how many statements
// each operation runs with the token on the rows of SeedAsync.
public abstract class CancelledStatementBehaviour<TStore>(
    IReadOnlyDictionary<string, int> statements
) : SchedulingSuite<TStore>
{
    protected const string Subscription = "billing";
    protected const string Producer = "orders";

    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Due,
        TimeSpan.FromHours(1)
    );

    // Opens a session to the harness's database that fails a chosen statement.
    protected abstract Task<FailingSession> OpenFailingAsync(SchedulingHarness<TStore> harness);

    [Theory]
    [MemberData(
        nameof(CancelledStatementOperations.All),
        MemberType = typeof(CancelledStatementOperations)
    )]
    public async Task Operation_CancelledAsAStatementFails_ThrowsTheCallersCancellationAndWritesNothing(
        string operation
    )
    {
        await using var harness = await HarnessAsync();
        var seeded = await SeedAsync(harness);
        var before = await RowsAsync(harness);

        for (int statement = 1; statement <= statements[operation]; statement++)
        {
            await using var session = await OpenFailingAsync(harness);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

            var thrown = await FailAtAsync(harness, seeded, session, operation, statement, caller);

            string at = $"{operation}, statement {statement}: {thrown}";
            Assert.True(thrown?.GetType() == typeof(OperationCanceledException), at);
            var cancelled = (OperationCanceledException)thrown;
            Assert.True(caller.Token == cancelled.CancellationToken, at);
            Assert.True(session.Caused(cancelled.InnerException), at);
        }

        Assert.Equal(before, await RowsAsync(harness));
    }

    // A lock timeout is a DbException too, and a caller who did not cancel must see it.
    [Theory]
    [MemberData(
        nameof(CancelledStatementOperations.All),
        MemberType = typeof(CancelledStatementOperations)
    )]
    public async Task Operation_FailingAtAStatementWithoutCancellation_ThrowsTheDriversException(
        string operation
    )
    {
        await using var harness = await HarnessAsync();
        var seeded = await SeedAsync(harness);

        for (int statement = 1; statement <= statements[operation]; statement++)
        {
            await using var session = await OpenFailingAsync(harness);

            var thrown = await FailAtAsync(
                harness,
                seeded,
                session,
                operation,
                statement,
                caller: null
            );

            Assert.True(session.Caused(thrown), $"{operation}, statement {statement}: {thrown}");
        }
    }

    // What follows the counted statements, a publication's or a handler's outcome, ignores the token.
    // The operation then ends as it does without a cancellation, and an uncounted statement with the
    // token shows here.
    [Theory]
    [MemberData(
        nameof(CancelledStatementOperations.All),
        MemberType = typeof(CancelledStatementOperations)
    )]
    public async Task Operation_CancelledAfterItsLastStatementWithTheToken_IsNotCancelled(
        string operation
    )
    {
        await using var harness = await HarnessAsync();
        var seeded = await SeedAsync(harness);
        await using var session = await OpenFailingAsync(harness);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var thrown = await FailAtAsync(
            harness,
            seeded,
            session,
            operation,
            statements[operation] + 1,
            caller
        );

        Assert.False(thrown is OperationCanceledException, thrown?.ToString());
    }

    private static async Task<Exception?> FailAtAsync(
        SchedulingHarness<TStore> harness,
        Seeded seeded,
        FailingSession session,
        string operation,
        int statement,
        CancellationTokenSource? caller
    )
    {
        var token = caller?.Token ?? Token;
        if (Dispatches(operation))
        {
            session.FailAt(statement, caller);
            return await Record.ExceptionAsync(() =>
                DispatchAsync(harness, session.Connection, token)
            );
        }

        await using var transaction = await session.BeginAsync(Token);
        session.FailAt(statement, caller);
        var thrown = await Record.ExceptionAsync(() =>
            RunAsync(harness, seeded, operation, transaction, token)
        );
        // The rollback runs.
        session.FailAt(0, caller: null);
        return thrown;
    }

    // A dispatch begins its own transactions.
    protected static bool Dispatches(string operation) => operation == "dispatch";

    protected static Task DispatchAsync(
        SchedulingHarness<TStore> harness,
        DbConnection connection,
        CancellationToken token
    ) => harness.Storage.Dispatcher(new RecordingPublisher()).DispatchAsync(connection, 10, token);

    // A pending message and a pending delivery, two dead letters of each kind, a pending
    // occurrence, a set that lacks one contribution, and a generation.
    protected static async Task<Seeded> SeedAsync(SchedulingHarness<TStore> harness)
    {
        var storage = harness.Storage;
        var delivery = Incoming();
        var occurrence = Occurrence();
        var set = Set();
        var generation = new RecurringIntentKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        IncomingMessage[] deadDeliveries = [Incoming(), Incoming()];
        OutgoingMessage[] deadMessages = [Message(), Message()];
        await harness.CommitAsync(async transaction =>
        {
            foreach (var incoming in deadDeliveries.Append(delivery))
                await storage.Inbox.ReceiveAsync(transaction, Subscription, incoming, Token);
            foreach (var message in deadMessages.Append(Message()))
                await storage.Outbox.EnqueueAsync(transaction, message, Token);

            await harness.DueIntents().StageAsync(transaction, occurrence, Due, Message(), Token);
            var sets = harness.ContributionSets();
            await sets.RegisterAsync(transaction, set, Definition(), Token);
            await sets.AddAsync(transaction, set, "ana", Value(), Token);
            await harness.Recurrence.RegisterAsync(
                transaction,
                generation,
                Hourly,
                MissedOccurrences.CatchUp(10),
                Token
            );
        });
        const string Dead = """
            failure_count = 1, failures_since_redrive = 1, revision = 1, last_failed_at = @at,
            last_failure_code = 'gone', dead_lettered_at = @at
            """;
        foreach (var dead in deadDeliveries)
            await storage.SetAsync(storage.InboxTable, dead.MessageId, Dead, Due);
        foreach (var dead in deadMessages)
            await storage.SetAsync(
                storage.OutboxTable,
                dead.MessageId,
                "attempts = 1, " + Dead,
                Due
            );

        return new(delivery, occurrence, set, generation);
    }

    // One operation on the rows of SeedAsync, in the transaction or, for a dispatch, on its connection.
    protected static Task RunAsync(
        SchedulingHarness<TStore> harness,
        Seeded seeded,
        string operation,
        DbTransaction transaction,
        CancellationToken token
    )
    {
        var storage = harness.Storage;
        var message = Message();
        return operation switch
        {
            "enqueue" => storage.Outbox.EnqueueAsync(transaction, message, token),
            "list outbox" => storage.OutboxDeadLetters.ListAsync(
                transaction,
                message.RouteKey,
                new DeadLetterQuery(),
                token
            ),
            "get outbox" => storage.OutboxDeadLetters.GetAsync(
                transaction,
                message.RouteKey,
                Guid.NewGuid(),
                token
            ),
            "redrive outbox" => storage.OutboxDeadLetters.RedriveAsync(
                transaction,
                message.RouteKey,
                Guid.NewGuid(),
                1,
                token
            ),
            "discard outbox" => storage.OutboxDeadLetters.DiscardAsync(
                transaction,
                message.RouteKey,
                Guid.NewGuid(),
                1,
                token
            ),
            "backlog" => storage.BacklogAsync(transaction, message.RouteKey, token),
            "inbox backlog" => storage.InboxBacklogAsync(transaction, token),
            "due-intent backlog" => harness.BacklogAsync(transaction, token),
            "delete completed" => storage.DeleteCompletedAsync(
                transaction,
                message.RouteKey,
                Due,
                token: token
            ),
            "receive" => storage.Inbox.ReceiveAsync(transaction, Subscription, Incoming(), token),
            "receive again" => storage.Inbox.ReceiveAsync(
                transaction,
                Subscription,
                seeded.Delivery,
                token
            ),
            "process" => storage
                .Processor()
                .ProcessAsync(
                    transaction,
                    Subscription,
                    new RecordingHandler<TStore>(),
                    batchSize: 1,
                    token
                ),
            "list inbox" => storage.InboxDeadLetters.ListAsync(
                transaction,
                Subscription,
                Producer,
                new DeadLetterQuery(),
                token
            ),
            "get inbox" => storage.InboxDeadLetters.GetAsync(
                transaction,
                Subscription,
                Producer,
                Guid.NewGuid(),
                token
            ),
            "redrive inbox" => storage.InboxDeadLetters.RedriveAsync(
                transaction,
                Subscription,
                Producer,
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                token
            ),
            "discard inbox" => storage.InboxDeadLetters.DiscardAsync(
                transaction,
                Subscription,
                Producer,
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                token
            ),
            "delete processed" => storage.DeleteProcessedAsync(
                transaction,
                Subscription,
                Producer,
                Due,
                token
            ),
            "stage" => harness
                .DueIntents()
                .StageAsync(transaction, Occurrence(), Due, message, token),
            "suppress" => harness.DueIntents().SuppressAsync(transaction, seeded.Occurrence, token),
            "suppress pending" => harness
                .DueIntents()
                .SuppressPendingAsync(transaction, Scope, seeded.Occurrence.ScheduleId, 10, token),
            "release" => harness.DueIntents().ReleaseAsync(transaction, Scope, Due, 10, token),
            "delete closed" => harness.DeleteClosedAsync(transaction, Scope, Due, 10, token),
            "register set" => harness
                .ContributionSets()
                .RegisterAsync(transaction, Set(), Definition(), token),
            "complete set" => harness
                .ContributionSets()
                .AddAsync(transaction, seeded.Set, "ben", Value(), token),
            "time out set" => harness
                .ContributionSets()
                .TimeoutAsync(transaction, seeded.Set, Due, token),
            "register recurrence" => harness.Recurrence.RegisterAsync(
                transaction,
                new(Scope, Guid.NewGuid(), Guid.NewGuid()),
                Hourly,
                MissedOccurrences.CatchUp(10),
                token
            ),
            "plan recurrence" => harness.Recurrence.PlanAsync(
                transaction,
                seeded.Generation,
                Hourly,
                MissedOccurrences.CatchUp(10),
                Due,
                10,
                new Envelopes(message),
                token
            ),
            "stop recurrence" => harness.Recurrence.StopAsync(
                transaction,
                seeded.Generation,
                10,
                token
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    private static Task<List<string>> RowsAsync(SchedulingHarness<TStore> harness) =>
        StoredRows.ReadAsync(
            harness.Storage.Reads,
            [
                harness.Storage.OutboxTable,
                harness.Storage.InboxTable,
                harness.DueIntentTable,
                harness.SetTable,
                harness.ContributionTable,
                harness.GenerationTable,
            ],
            Token
        );

    private static IncomingMessage Incoming() =>
        new(Guid.NewGuid(), Producer, "orders.placed", 1, Json("""{"amount":7}"""));

    protected sealed record Seeded(
        IncomingMessage Delivery,
        DueIntentKey Occurrence,
        ContributionSetKey Set,
        RecurringIntentKey Generation
    );

    private sealed class Envelopes(OutgoingMessage message) : IRecurrenceEnvelopeFactory
    {
        public OutgoingMessage Create(RecurringOccurrence occurrence) =>
            new(
                occurrence.MessageId,
                message.RouteKey,
                message.MessageName,
                message.SchemaVersion,
                message.Payload
            );
    }
}
