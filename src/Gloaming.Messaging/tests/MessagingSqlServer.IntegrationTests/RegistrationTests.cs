using Gloaming.Messaging.StorageBehaviour;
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
    public void ProcessorRetryDelay_Negative_IsRejectedOnRegistration()
    {
        var table = new StorageTable("billing", "inbox");
        var negative = TimeSpan.FromTicks(-1);

        Assert.Throws<ArgumentOutOfRangeException>("retryDelay", () =>
            new ServiceCollection().AddSqlServerInboxProcessor<Billing>(table, negative)
        );
    }

    [Fact]
    public void Outbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddSqlServerOutbox<Billing>(table),
            (services, table) => services.AddSqlServerOutboxDeadLetters<Billing>(table),
            (services, table) =>
                services.AddSqlServerOutboxDispatcher<Billing, IMessagePublisher>(
                    table,
                    new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
                )
        );

    [Fact]
    public Task RouteSelection_ChangedAfterTheRegistration_DoesNotChangeTheDispatcher() =>
        RouteSelection.IsFixedAtRegistrationAsync<Billing>(
            (services, options) =>
                services.AddSqlServerOutboxDispatcher<Billing, RecordingPublisher>(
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
                services.AddSqlServerWorkflow<Billing, Order, OrderState>(table, definition)
        );
    }

    private sealed class Billing;

    private sealed record Order;

    private sealed record OrderState;
}
