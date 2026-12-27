using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The rule for a repeated registration on each registration method of the package.
public sealed class RegistrationTests
{
    [Fact]
    public void Inbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqlServerInbox<Billing>(table),
            (services, table) => services.AddSqlServerInboxDeadLetters<Billing>(table),
            (services, table) => services.AddSqlServerInboxProcessor<Billing>(table, TimeSpan.Zero)
        );

    [Fact]
    public void InboxProcessor_RegisteredAgainWithAnInvalidTable_IsRefusedForTheTable() =>
        RepeatedRegistration.WithAnInvalidTableIsRefusedForTheTable(
            (services, table) => services.AddSqlServerInboxProcessor<Billing>(table, TimeSpan.Zero),
            [
                null,
                new StorageTable(new string('s', 129), "inbox"),
                new StorageTable("billing", new string('t', 129)),
            ]
        );

    [Fact]
    public void ProcessorRetryDelay_Negative_IsRejectedOnRegistration()
    {
        var table = new StorageTable("billing", "inbox");
        var negative = TimeSpan.FromTicks(-1);

        Assert.Throws<ArgumentOutOfRangeException>("retryDelay", () =>
            new ServiceCollection().AddSqlServerInboxProcessor<Billing>(table, negative)
        );
    }

    // A refused dispatcher leaves out its publisher too.
    [Fact]
    public void Outbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore()
    {
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqlServerOutbox<Billing>(table),
            (services, table) => services.AddSqlServerOutboxDeadLetters<Billing>(table)
        );
        RepeatedRegistration.OtherIsRefusedNaming<Billing>(
            AddDispatcher<IMessagePublisher>,
            AddDispatcher<RecordingPublisher>
        );

        static void AddDispatcher<TPublisher>(IServiceCollection services, StorageTable table)
            where TPublisher : class, IMessagePublisher =>
            services.AddSqlServerOutboxDispatcher<Billing, TPublisher>(
                table,
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
            );
    }

    [Fact]
    public void DispatcherRegistration_WithAZeroLease_IsRejectedAndAddsNothing()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>("options", () =>
            services.AddSqlServerOutboxDispatcher<Billing, RecordingPublisher>(
                SqlServerBilling.Outbox,
                new() { LeaseDuration = TimeSpan.Zero }
            )
        );
        Assert.Empty(services);
    }

    // A workflow is registered for its start input and state; the store only names its outbox.
    [Fact]
    public void Workflow_RegisteredTwiceForOneStartAndState_IsRefusedNamingThem()
    {
        var definition = new WorkflowBuilder<Order, OrderState>("order", 1, new())
            .StartWith(
                new StartHandler<Order, OrderState>((_, _) => throw new NotSupportedException())
            )
            .Build();

        RepeatedRegistration.IsRefusedNaming<Order>(
            (services, table) =>
                services.AddSqlServerWorkflow<Billing, Order, OrderState>(table, definition)
        );
    }

    private sealed class Billing;

    private sealed record Order;

    private sealed record OrderState;
}
