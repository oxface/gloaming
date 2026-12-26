using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// The rule for a repeated registration on each registration method of the package.
public sealed class RegistrationTests
{
    [Fact]
    public void Inbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqliteInbox<Billing>(table),
            (services, table) => services.AddSqliteInboxDeadLetters<Billing>(table),
            (services, table) => services.AddSqliteInboxProcessor<Billing>(table, TimeSpan.Zero)
        );

    [Fact]
    public void ProcessorRetryDelay_Negative_IsRejectedOnConstructionAndRegistration()
    {
        var table = new StorageTable("billing", "inbox");
        var negative = TimeSpan.FromTicks(-1);

        Assert.Throws<ArgumentOutOfRangeException>("retryDelay", () =>
            new SqliteInboxProcessor<Billing>(table, negative)
        );
        Assert.Throws<ArgumentOutOfRangeException>("retryDelay", () =>
            new ServiceCollection().AddSqliteInboxProcessor<Billing>(table, negative)
        );
    }

    // A refused dispatcher leaves out its publisher too.
    [Fact]
    public void Outbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore()
    {
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqliteOutbox<Billing>(table),
            (services, table) => services.AddSqliteOutboxDeadLetters<Billing>(table)
        );
        RepeatedRegistration.OtherIsRefusedNaming<Billing>(
            AddDispatcher<IMessagePublisher>,
            AddDispatcher<RecordingPublisher>
        );

        static void AddDispatcher<TPublisher>(IServiceCollection services, StorageTable table)
            where TPublisher : class, IMessagePublisher =>
            services.AddSqliteOutboxDispatcher<Billing, TPublisher>(
                table,
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
            );
    }

    [Fact]
    public void DueIntentsAndContributionSets_RegisteredTwiceForOneStore_AreRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqliteDueIntents<Billing>(table, SqliteBilling.Outbox),
            (services, table) =>
                services.AddSqliteContributionSets<Billing>(
                    table,
                    new StorageTable(table.Schema, "contributions")
                )
        );

    [Fact]
    public void Recurrence_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqliteRecurrence<Billing>(table)
        );

    [Fact]
    public Task RouteSelection_ChangedAfterTheRegistration_DoesNotChangeTheDispatcher() =>
        RouteSelection.IsFixedAtRegistrationAsync<Billing>(
            (services, options) =>
                services.AddSqliteOutboxDispatcher<Billing, RecordingPublisher>(
                    new StorageTable("billing", "outbox"),
                    options
                )
        );

    // A workflow is registered for its start input and state; the store only names its outbox.
    [Fact]
    public void Workflow_RegisteredTwiceForOneStartAndState_IsRefusedNamingThem()
    {
        var definition = new WorkflowBuilder<Order, OrderState>("order", 1, new())
            .StartWith((_, _) => throw new NotSupportedException())
            .Build();

        RepeatedRegistration.IsRefusedNaming<Order>(
            (services, table) =>
                services.AddSqliteWorkflow<Billing, Order, OrderState>(table, definition)
        );
    }

    private sealed class Billing;

    private sealed record Order;

    private sealed record OrderState;
}
