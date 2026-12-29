using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.WorkflowBehaviour;

namespace Gloaming.Messaging.Sqlite.Tests;

// What the caller of a workflow, a contribution set or a recurrence receives when the outbox or the
// due intents that a consumer supplied fail. The operation can have written its own rows by then,
// so each case counts them. The database decides nothing here, so SQLite stands for all of them.
public sealed class RoleCancellationTests : SchedulingSuite<BillingStore>
{
    private static readonly StorageTable Processes = new("main", "processes");

    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Due,
        TimeSpan.FromHours(1)
    );

    // Each operation, the role's call that fails, and the rows that its transaction then sees: the
    // seeded set's due intent and what the operation and the calls before had written.
    private static readonly Dictionary<string, (int Call, Written Written)> Operations = new()
    {
        ["start workflow"] = (1, new(Workflows: 1, DueIntents: 1, Outgoing: 0)),
        ["register set"] = (1, new(Workflows: 0, DueIntents: 1, Outgoing: 0)),
        ["complete set: notice"] = (1, new(Workflows: 0, DueIntents: 1, Outgoing: 0)),
        ["complete set: signal"] = (2, new(Workflows: 0, DueIntents: 1, Outgoing: 1)),
        ["time out set: notice"] = (1, new(Workflows: 0, DueIntents: 1, Outgoing: 0)),
        ["time out set: signal"] = (2, new(Workflows: 0, DueIntents: 1, Outgoing: 1)),
        ["plan recurrence"] = (2, new(Workflows: 0, DueIntents: 2, Outgoing: 0)),
        ["stop recurrence"] = (1, new(Workflows: 0, DueIntents: 1, Outgoing: 0)),
    };

    public static TheoryData<string> Names { get; } = new(Operations.Keys);

    public static TheoryData<string, string> NamesAndShapes { get; } =
        new MatrixTheoryData<string, string>(
            [.. Operations.Keys],
            ["driver", "save", "query", "another token"]
        );

    [Theory]
    [MemberData(nameof(NamesAndShapes))]
    public async Task Role_ReportingTheCancellationItsOwnWay_ThrowsTheCallersCancellationAndKeepsTheRowsWritten(
        string operation,
        string shape
    )
    {
        var failure = CancelledStatement.Create(shape);

        var (caller, thrown) = await FailAsync(operation, failure, cancel: true);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // A consumer's method without async throws before it returns its task.
    [Theory]
    [MemberData(nameof(Names))]
    public async Task Role_CancelledBeforeItReturnsItsTask_ThrowsTheCallersCancellation(
        string operation
    )
    {
        var failure = CancelledStatement.Create("driver");

        var (caller, thrown) = await FailAsync(
            operation,
            failure,
            cancel: true,
            beforeItsTask: true
        );

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Role_RefusingAfterTheCallerCancelled_ThrowsTheRefusal(string operation)
    {
        var refusal = new InvalidOperationException("refused by the consumer");

        var (_, thrown) = await FailAsync(operation, refusal, cancel: true);

        Assert.Same(refusal, thrown);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Role_FailingWithoutCancellation_ThrowsThatFailure(string operation)
    {
        var failure = CancelledStatement.Create("driver");

        var (_, thrown) = await FailAsync(operation, failure, cancel: false);

        Assert.Same(failure, thrown);
    }

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await SqliteScheduling.CreateAsync<BillingStore>();

    // Runs the operation, checks what its transaction holds, rolls that back and checks that it is
    // gone.
    private async Task<(CancellationToken Caller, Exception? Thrown)> FailAsync(
        string operation,
        Exception failure,
        bool cancel,
        bool beforeItsTask = false
    )
    {
        await using var harness = await HarnessAsync();
        await harness.ExecuteAsync(SqliteMessagingSchema.CreateWorkflowTableSql(Processes));
        var set = Set();
        await RegisterAsync(harness, set, Definition());
        await AddAsync(harness, set, "ana");
        var generation = new RecurringIntentKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await harness.CommitAsync(transaction =>
            harness.Recurrence.RegisterAsync(
                transaction,
                generation,
                Hourly,
                MissedOccurrences.CatchUp(10),
                Token
            )
        );

        var (call, written) = Operations[operation];
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var roles = new FailingRoles(
            harness.Storage.Outbox,
            harness.DueIntents(),
            call,
            cancel ? caller : null,
            failure,
            beforeItsTask
        );
        Exception? thrown;
        await using (var transaction = await harness.Storage.BeginAsync())
        {
            thrown = await Record.ExceptionAsync(() =>
                RunAsync(operation, transaction.Transaction, roles, set, generation, caller.Token)
            );

            Assert.Equal(caller.Token, roles.Received);
            Assert.Equal(written, await ReadAsync(harness, transaction.Transaction));
            await transaction.RollbackAsync();
        }

        await using var afterwards = await harness.Storage.BeginAsync();
        Assert.Equal(new(0, 1, 0), await ReadAsync(harness, afterwards.Transaction));
        return (caller.Token, thrown);
    }

    private static Task RunAsync(
        string operation,
        DbTransaction transaction,
        FailingRoles roles,
        ContributionSetKey set,
        RecurringIntentKey generation,
        CancellationToken caller
    )
    {
        var workflow = new SqliteWorkflow<BillingStore, SetupWorkspace, WorkspaceState>(
            Processes,
            roles,
            new WorkspaceMethods().Define()
        );
        var sets = new SqliteContributionSets<BillingStore>(
            SqliteScheduling.Sets,
            SqliteScheduling.Contributions,
            roles,
            roles
        );
        var recurrence = new SqliteRecurringIntents<BillingStore>(
            SqliteScheduling.Generations,
            roles
        );
        return operation switch
        {
            "start workflow" => workflow.StartAsync(
                transaction,
                new(Guid.NewGuid()),
                new("workspace"),
                caller
            ),
            "register set" => sets.RegisterAsync(transaction, Set(), Definition(), caller),
            "complete set: notice" or "complete set: signal" => sets.AddAsync(
                transaction,
                set,
                "ben",
                Value(),
                caller
            ),
            "time out set: notice" or "time out set: signal" => sets.TimeoutAsync(
                transaction,
                set,
                Due,
                caller
            ),
            "plan recurrence" => recurrence.PlanAsync(
                transaction,
                generation,
                Hourly,
                MissedOccurrences.CatchUp(10),
                Due.AddHours(1),
                10,
                new EnvelopeFactory(occurrence =>
                    new(occurrence.MessageId, "billing.route", "billing.reminder", 1, Json("1"))
                ),
                caller
            ),
            "stop recurrence" => recurrence.StopAsync(transaction, generation, 10, caller),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    private static async Task<Written> ReadAsync(
        SchedulingHarness<BillingStore> harness,
        DbTransaction transaction
    )
    {
        return new(
            await CountAsync("\"main\".\"processes\""),
            await CountAsync(harness.DueIntentTable),
            await CountAsync(harness.Storage.OutboxTable)
        );

        async Task<long> CountAsync(string table)
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT count(*) FROM {table}";
            return (long)(await command.ExecuteScalarAsync(Token))!;
        }
    }

    private sealed record Written(long Workflows, long DueIntents, long Outgoing);

    // The consumer's outbox and due intents around the provided ones. One call fails, before it
    // writes.
    private sealed class FailingRoles(
        IOutbox<BillingStore> outbox,
        IDueIntents<BillingStore> dueIntents,
        int failingCall,
        CancellationTokenSource? caller,
        Exception failure,
        bool beforeItsTask
    ) : IOutbox<BillingStore>, IDueIntents<BillingStore>
    {
        private int _calls;

        public CancellationToken Received { get; private set; }

        public Task EnqueueAsync(
            DbTransaction transaction,
            OutgoingMessage message,
            CancellationToken cancellationToken
        ) =>
            InTurnAsync(
                async () =>
                {
                    await outbox.EnqueueAsync(transaction, message, cancellationToken);
                    return true;
                },
                cancellationToken
            );

        public Task StageAsync(
            DbTransaction transaction,
            DueIntentKey key,
            DateTimeOffset dueAt,
            OutgoingMessage message,
            CancellationToken cancellationToken
        ) =>
            InTurnAsync(
                async () =>
                {
                    await dueIntents.StageAsync(
                        transaction,
                        key,
                        dueAt,
                        message,
                        cancellationToken
                    );
                    return true;
                },
                cancellationToken
            );

        public Task<DueIntentSuppression> SuppressAsync(
            DbTransaction transaction,
            DueIntentKey key,
            CancellationToken cancellationToken
        ) =>
            InTurnAsync(
                () => dueIntents.SuppressAsync(transaction, key, cancellationToken),
                cancellationToken
            );

        public Task<DueIntentBatchSuppression> SuppressPendingAsync(
            DbTransaction transaction,
            string scopeKey,
            Guid scheduleId,
            int maxCount,
            CancellationToken cancellationToken
        ) =>
            InTurnAsync(
                () =>
                    dueIntents.SuppressPendingAsync(
                        transaction,
                        scopeKey,
                        scheduleId,
                        maxCount,
                        cancellationToken
                    ),
                cancellationToken
            );

        public Task<IReadOnlyList<Guid>> ReleaseAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset cutoff,
            int maxCount,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        private Task<T> InTurnAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
        {
            Received = cancellationToken;
            if (++_calls != failingCall)
                return call();

            caller?.Cancel();

            return beforeItsTask ? throw failure : FailAsync();

            async Task<T> FailAsync()
            {
                await Task.Yield();
                throw failure;
            }
        }
    }
}
