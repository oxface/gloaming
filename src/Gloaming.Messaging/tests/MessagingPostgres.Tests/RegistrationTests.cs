using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.Postgres.Tests;

// The rule for a repeated registration on each registration method of the package.
public sealed class RegistrationTests
{
    [Fact]
    public void Inbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddPostgresInbox<Billing>(table),
            (services, table) => services.AddPostgresInboxDeadLetters<Billing>(table),
            (services, table) =>
                services.AddPostgresInboxProcessor<Billing>(table, new(TimeSpan.Zero))
        );

    [Fact]
    public void Outbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddPostgresOutbox<Billing>(table),
            (services, table) => services.AddPostgresOutboxDeadLetters<Billing>(table),
            (services, table) =>
                services.AddPostgresOutboxDispatcher<Billing, IMessagePublisher>(
                    table,
                    new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
                )
        );

    [Fact]
    public Task RouteSelection_ChangedAfterTheRegistration_DoesNotChangeTheDispatcher() =>
        RouteSelection.IsFixedAtRegistrationAsync<Billing>(
            (services, options) =>
                services.AddPostgresOutboxDispatcher<Billing, RecordingPublisher>(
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
                services.AddPostgresWorkflow<Billing, Order, OrderState>(table, definition)
        );
    }

    [Fact]
    public void Scheduling_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) =>
                services.AddPostgresDueIntents<Billing>(table, PostgresBilling.Outbox),
            (services, table) =>
                services.AddPostgresContributionSets<Billing>(
                    table,
                    PostgresScheduling.Contributions
                ),
            (services, table) => services.AddPostgresRecurrence<Billing>(table)
        );

    private sealed class Billing;

    private sealed record Order;

    private sealed record OrderState;
}
