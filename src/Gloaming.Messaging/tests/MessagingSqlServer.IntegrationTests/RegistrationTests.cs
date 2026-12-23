using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The rule for a repeated registration on each registration method of the package.
public sealed class RegistrationTests
{
    [Fact]
    public void Inbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqlServerInbox<Billing>(table),
            (services, table) => services.AddSqlServerInboxDeadLetters<Billing>(table),
            (services, table) =>
                services.AddSqlServerInboxProcessor<Billing>(table, new(TimeSpan.Zero))
        );

    [Fact]
    public void Outbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqlServerOutbox<Billing>(table),
            (services, table) => services.AddSqlServerOutboxDeadLetters<Billing>(table),
            (services, table) =>
                services.AddSqlServerOutboxDispatcher<Billing, IMessagePublisher>(
                    table,
                    new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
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
                services.AddSqlServerWorkflow<Billing, Order, OrderState>(table, definition)
        );
    }

    private sealed class Billing;

    private sealed record Order;

    private sealed record OrderState;
}
