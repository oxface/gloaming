using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// Each statement that a storage or scheduling operation runs with the caller's token. Most of them
// run after the operation took the write lock, where no other session can make them wait, so SQLite
// itself fails them. SqliteWorkflowCancellationTests has a workflow's statements.
public sealed class SqliteStatementCancellationTests : SchedulingSuite<BillingStore>
{
    private const string Subscription = "billing";
    private const string Producer = "orders";

    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Due,
        TimeSpan.FromHours(1)
    );

    // How many statements each operation runs with the token on the rows of SeedAsync. What follows
    // them, a publication's or a handler's outcome and the second half of a release, ignores it.
    private static readonly Dictionary<string, int> Operations = new()
    {
        ["enqueue"] = 1,
        ["dispatch"] = 2,
        ["list outbox"] = 1,
        ["get outbox"] = 1,
        ["redrive outbox"] = 1,
        ["backlog"] = 1,
        ["delete completed"] = 1,
        ["receive"] = 1,
        ["receive again"] = 2,
        ["process"] = 3,
        ["list inbox"] = 1,
        ["get inbox"] = 1,
        ["redrive inbox"] = 1,
        ["delete processed"] = 1,
        ["stage"] = 1,
        ["suppress"] = 3,
        ["suppress pending"] = 2,
        ["release"] = 1,
        ["delete closed"] = 1,
        ["register set"] = 2,
        ["complete set"] = 10,
        ["time out set"] = 7,
        ["register recurrence"] = 1,
        ["plan recurrence"] = 4,
        ["stop recurrence"] = 5,
    };

    // The last value: whether the statement's second row fails instead of its execution.
    public static TheoryData<string, int, bool> Statements
    {
        get
        {
            var statements = new TheoryData<string, int, bool>
            {
                { "list outbox", 1, true },
                { "list inbox", 1, true },
            };
            foreach (var (operation, count) in Operations)
                for (int statement = 1; statement <= count; statement++)
                    statements.Add(operation, statement, false);

            return statements;
        }
    }

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Operation_CancelledAsAStatementFails_ThrowsTheCallersCancellation(
        string operation,
        int statement,
        bool afterFirstRow
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FailAtAsync(operation, statement, afterFirstRow, caller)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.True(FailingSqliteConnection.Caused(cancelled.InnerException));
    }

    // A lock timeout is a SqliteException too, and a caller who did not cancel must see it.
    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Operation_FailingAtAStatementWithoutCancellation_ThrowsTheDriversException(
        string operation,
        int statement,
        bool afterFirstRow
    )
    {
        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            FailAtAsync(operation, statement, afterFirstRow, caller: null)
        );

        Assert.True(FailingSqliteConnection.Caused(failure));
    }

    // The statements that another one with the token follows.
    public static TheoryData<string, int> StatementsBeforeAnother
    {
        get
        {
            var statements = new TheoryData<string, int>();
            foreach (var (operation, count) in Operations)
                for (int statement = 1; statement < count; statement++)
                    statements.Add(operation, statement);

            return statements;
        }
    }

    // The statement itself succeeds, and the driver refuses the token at the next one with a
    // cancellation that doesn't carry it.
    [Theory]
    [MemberData(nameof(StatementsBeforeAnother))]
    public async Task Operation_CancelledBetweenTwoStatements_ThrowsTheCallersCancellation(
        string operation,
        int statement
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(
                operation,
                connection => connection.CancelDuring(statement, caller),
                caller.Token
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await SqliteScheduling.CreateAsync<BillingStore>();

    private Task FailAtAsync(
        string operation,
        int statement,
        bool afterFirstRow,
        CancellationTokenSource? caller
    ) =>
        RunAsync(
            operation,
            connection => connection.FailAt(statement, caller, afterFirstRow),
            caller?.Token ?? Token
        );

    // Arms the connection when the next statement is the operation's first.
    private async Task RunAsync(
        string operation,
        Action<FailingSqliteConnection> arm,
        CancellationToken token
    )
    {
        await using var harness = await HarnessAsync();
        var seeded = await SeedAsync(harness);
        await using var connection = new FailingSqliteConnection(
            harness.Storage.Reads.ConnectionString
        );
        await connection.OpenAsync(Token);
        if (operation == "dispatch")
        {
            arm(connection);
            await harness
                .Storage.Dispatcher(new RecordingPublisher())
                .DispatchNextAsync(connection, token);
            return;
        }

        await using var transaction = connection.BeginTransaction(deferred: true);
        arm(connection);
        await RunAsync(harness, seeded, operation, transaction, token);
    }

    // A pending message and a pending delivery, two dead letters of each kind, a pending
    // occurrence, a set that lacks one contribution, and a generation.
    private static async Task<Seeded> SeedAsync(SchedulingHarness<BillingStore> harness)
    {
        var storage = harness.Storage;
        var delivery = Incoming();
        var occurrence = Occurrence();
        var set = Set();
        var generation = new RecurringIntentKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await harness.CommitAsync(async transaction =>
        {
            foreach (var incoming in (IncomingMessage[])[Incoming(), Incoming(), delivery])
            {
                await storage.Inbox.ReceiveAsync(transaction, Subscription, incoming, Token);
                await storage.Outbox.EnqueueAsync(transaction, Message(), Token);
            }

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
        const string dead = """
            failure_count = 1, failures_since_redrive = 1, revision = 1, last_failed_at = 1,
            last_failure_code = 'gone', dead_lettered_at = 1
            """;
        await harness.ExecuteAsync($"UPDATE {storage.InboxTable} SET {dead} WHERE rowid <= 2");
        await harness.ExecuteAsync(
            $"UPDATE {storage.OutboxTable} SET attempts = 1, {dead} WHERE rowid <= 2"
        );
        return new(delivery, occurrence, set, generation);
    }

    private static Task RunAsync(
        SchedulingHarness<BillingStore> harness,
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
            "backlog" => SqliteOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                SqliteBilling.Outbox,
                message.RouteKey,
                token
            ),
            "delete completed" => SqliteOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                SqliteBilling.Outbox,
                message.RouteKey,
                Due,
                10,
                token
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
                .ProcessNextAsync(
                    transaction,
                    Subscription,
                    new RecordingHandler<BillingStore>(),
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
            "delete processed" => SqliteInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                SqliteBilling.Inbox,
                Subscription,
                Producer,
                Due,
                10,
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
            "delete closed" => SqliteDueIntentRetention.DeleteClosedBatchAsync(
                transaction,
                SqliteScheduling.DueIntents,
                Scope,
                Due,
                10,
                token
            ),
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
                new EnvelopeFactory(occurrence =>
                    new(
                        occurrence.MessageId,
                        message.RouteKey,
                        message.MessageName,
                        message.SchemaVersion,
                        message.Payload
                    )
                ),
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

    private static IncomingMessage Incoming() =>
        new(Guid.NewGuid(), Producer, "orders.placed", 1, Json("""{"amount":7}"""));

    private sealed record Seeded(
        IncomingMessage Delivery,
        DueIntentKey Occurrence,
        ContributionSetKey Set,
        RecurringIntentKey Generation
    );
}
