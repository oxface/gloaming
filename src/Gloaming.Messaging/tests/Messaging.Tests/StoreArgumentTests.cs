using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.TestSupport;

namespace Gloaming.Messaging.Tests;

// The arguments the store base classes refuse for every database package before they use the
// transaction. The stores here implement no step: a call that got past its arguments would fail on
// the first step or on the transaction.
public sealed class StoreArgumentTests
{
    private static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);
    private static readonly UntouchableTransaction Transaction = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DueIntentCall_WithAnInvalidArgument_IsRejectedBeforeUsingTheTransaction()
    {
        var intents = new Intents();
        var id = Guid.NewGuid();
        foreach (var instant in new[] { Due.AddTicks(1), Due.ToOffset(TimeSpan.FromHours(2)) })
        {
            await Assert.ThrowsAsync<ArgumentException>("dueAt", () =>
                intents.StageAsync(Transaction, new("billing", id, id), instant, Message(), Token)
            );
            await Assert.ThrowsAsync<ArgumentException>("cutoff", () =>
                intents.ReleaseAsync(Transaction, "billing", instant, 1, Token)
            );
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("maximum", () =>
            intents.ReleaseAsync(Transaction, "billing", Due, 0, Token)
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("maximum", () =>
            intents.SuppressPendingAsync(Transaction, "billing", id, 0, Token)
        );
        await Assert.ThrowsAsync<ArgumentException>("scopeKey", () =>
            intents.ReleaseAsync(Transaction, "billing ", Due, 1, Token)
        );
        await Assert.ThrowsAsync<ArgumentException>("scopeKey", () =>
            intents.SuppressPendingAsync(Transaction, "billing ", id, 1, Token)
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("scheduleId", () =>
            intents.SuppressPendingAsync(Transaction, "billing", Guid.Empty, 1, Token)
        );
    }

    // A caller can construct a dispatcher itself, without the registration's own check.
    [Fact]
    public void Dispatcher_WithAnEmptyRouteSelection_IsRejectedOnConstruction() =>
        Assert.Throws<ArgumentException>("options", () => new Dispatcher(new() { RouteKeys = [] }));

    // Before the timeout signal, the first thing a registration stages.
    [Fact]
    public async Task ContributionSet_LargerThanItsStoreAccepts_IsRejectedBeforeAnyWrite()
    {
        var definition = new ContributionSetDefinition(
            ["ana", "ben", "cyd"],
            2,
            Message(),
            new(Due, Message(), Message())
        );

        await Assert.ThrowsAsync<ArgumentException>("definition", () =>
            new Sets(maximumExpected: 2).RegisterAsync(
                Transaction,
                new("billing", Guid.NewGuid(), Guid.NewGuid()),
                definition,
                Token
            )
        );
    }

    [Fact]
    public async Task Planning_WithAMaximumExaminedOfZero_IsRejectedBeforeUsingTheTransaction() =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("maximumExamined", () =>
            new Recurrence().PlanAsync(
                Transaction,
                new("billing", Guid.NewGuid(), Guid.NewGuid()),
                new IntervalRecurrenceCalendar("hourly-v1", Due, TimeSpan.FromHours(1)),
                MissedOccurrences.Skip,
                Due,
                0,
                _ => throw new NotSupportedException(),
                Token
            )
        );

    // SQL Server ignores trailing spaces in an equality, so such a key would name another tenant's
    // workflow there.
    [Fact]
    public async Task WorkflowTenantKey_EndingInASpace_IsRejectedBeforeUsingTheTransaction()
    {
        var orders = new Orders();
        var key = new WorkflowKey(Guid.NewGuid(), "alpha ");
        var reply = new IncomingMessage(
            Guid.NewGuid(),
            "stock",
            "stock.reserved",
            1,
            JsonElement.Parse("{}")
        );
        foreach (
            var call in new Func<Task>[]
            {
                () => orders.StartAsync(Transaction, key, new(), Token),
                () => orders.HandleReplyAsync(Transaction, key, reply, Token),
                () => orders.SignalAsync(Transaction, key, new Order(), Token),
                () => orders.ReadAsync(Transaction, key, Token),
            }
        )
            await Assert.ThrowsAsync<ArgumentException>("key", call);
    }

    private static OutgoingMessage Message() =>
        new(Guid.NewGuid(), "billing.route", "billing.reminder", 1, JsonElement.Parse("{}"));

    private sealed class Billing;

    private sealed record Order;

    private sealed class Intents() : DueIntents<Billing>(1024)
    {
        protected override void RequireLocking(DbTransaction transaction) =>
            throw new NotSupportedException();

        protected override Task InsertAsync(
            DbTransaction transaction,
            DueIntentKey key,
            DateTimeOffset dueAt,
            OutgoingMessage message,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<DueIntentState?> LockAsync(
            DbTransaction transaction,
            DueIntentKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task CancelAsync(
            DbTransaction transaction,
            DueIntentKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<int> CancelPendingAsync(
            DbTransaction transaction,
            string scopeKey,
            Guid scheduleId,
            int maximum,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<bool> HasPendingAsync(
            DbTransaction transaction,
            string scopeKey,
            Guid scheduleId,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<IReadOnlyList<Guid>> ReleaseBatchAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset cutoff,
            int maximum,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private sealed class Sets(int maximumExpected)
        : ContributionSets<Billing>(new Outbox(), new Intents(), 1024, maximumExpected)
    {
        protected override void RequireLocking(DbTransaction transaction) =>
            throw new NotSupportedException();

        protected override Task InsertSetAsync(
            DbTransaction transaction,
            ContributionSetKey key,
            RetainedContributionSet retained,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<RetainedContributionSet?> LockSetAsync(
            DbTransaction transaction,
            ContributionSetKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<RetainedContribution?> ReadContributionAsync(
            DbTransaction transaction,
            ContributionSetKey key,
            string contributorId,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<int> CountContributionsAsync(
            DbTransaction transaction,
            ContributionSetKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task InsertContributionAsync(
            DbTransaction transaction,
            ContributionSetKey key,
            string contributorId,
            ContributionValue value,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task UpdateSetAsync(
            DbTransaction transaction,
            ContributionSetKey key,
            ContributionSetState state,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private sealed class Dispatcher(OutboxDispatchOptions options)
        : OutboxDispatcher<Billing>(new Publisher(), options, null, null, null)
    {
        protected override ValueTask<DbTransaction> BeginTransactionAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<RetainedOutgoing?> ClaimAsync(
            DbTransaction transaction,
            Guid leaseToken,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<bool> CompleteAsync(
            DbTransaction transaction,
            Guid messageId,
            Guid leaseToken
        ) => throw new NotSupportedException();

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            Guid messageId,
            Guid leaseToken,
            AccountedFailure failure
        ) => throw new NotSupportedException();
    }

    private sealed class Publisher : IMessagePublisher
    {
        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class Outbox : IOutbox<Billing>
    {
        public Task EnqueueAsync(
            DbTransaction transaction,
            OutgoingMessage message,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private sealed class Recurrence() : RecurringIntents<Billing>(new Intents())
    {
        protected override Task InsertAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            RetainedRecurringIntent generation,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<RetainedRecurringIntent?> LockAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task UpdateAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            RetainedRecurringIntent generation,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private sealed class Orders()
        : Workflow<Billing, Order, Order>(
            new Outbox(),
            new WorkflowBuilder<Order, Order>("order", 1, new())
                .StartWith((_, _) => throw new NotSupportedException())
                .Build()
        )
    {
        protected override void RequireLocking(DbTransaction transaction) =>
            throw new NotSupportedException();

        protected override Task<RetainedWorkflow?> FindAsync(
            DbTransaction transaction,
            string workflowType,
            WorkflowKey key,
            bool forTurn,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<bool> WaitForOpenStartAsync(
            DbTransaction transaction,
            string workflowType,
            WorkflowKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<bool> TryInsertAsync(
            DbTransaction transaction,
            RetainedWorkflow workflow,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        protected override Task<bool> TryUpdateAsync(
            DbTransaction transaction,
            RetainedWorkflow workflow,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}
