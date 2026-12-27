using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Postgres.Tests;

// What the registration of a scheduling store resolves to, and the rule for a repeated registration
// on each registration method of the package.
public sealed class RegistrationTests
{
    [Fact]
    public void Inbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore() =>
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddPostgresInbox<Billing>(table),
            (services, table) => services.AddPostgresInboxDeadLetters<Billing>(table),
            (services, table) => services.AddPostgresInboxProcessor<Billing>(table, TimeSpan.Zero)
        );

    [Fact]
    public void InboxProcessor_RegisteredAgainWithAnInvalidTable_IsRefusedForTheTable() =>
        RepeatedRegistration.WithAnInvalidTableIsRefusedForTheTable(
            (services, table) => services.AddPostgresInboxProcessor<Billing>(table, TimeSpan.Zero),
            [
                null,
                new StorageTable(new string('s', 64), "inbox"),
                new StorageTable("billing", new string('t', 64)),
            ]
        );

    // A refused dispatcher leaves out its publisher too.
    [Fact]
    public void Outbox_RegisteredTwiceForOneStore_IsRefusedNamingTheStore()
    {
        RepeatedRegistration.IsRefusedNaming<Billing>(
            (services, table) => services.AddPostgresOutbox<Billing>(table),
            (services, table) => services.AddPostgresOutboxDeadLetters<Billing>(table)
        );
        RepeatedRegistration.OtherIsRefusedNaming<Billing>(
            AddDispatcher<IMessagePublisher>,
            AddDispatcher<RecordingPublisher>
        );

        static void AddDispatcher<TPublisher>(IServiceCollection services, StorageTable table)
            where TPublisher : class, IMessagePublisher =>
            services.AddPostgresOutboxDispatcher<Billing, TPublisher>(
                table,
                new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
            );
    }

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
            .StartWith(
                new StartHandler<Order, OrderState>((_, _) => throw new NotSupportedException())
            )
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

    [Fact]
    public void Registration_OfDueIntentsAndContributionSets_ResolvesBothForTheirStore()
    {
        using var provider = new ServiceCollection()
            .AddPostgresOutbox<Billing>(PostgresBilling.Outbox)
            .AddPostgresDueIntents<Billing>(PostgresScheduling.DueIntents, PostgresBilling.Outbox)
            .AddPostgresContributionSets<Billing>(
                PostgresScheduling.Sets,
                PostgresScheduling.Contributions
            )
            .BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
        using var scope = provider.CreateScope();

        Assert.IsType<PostgresDueIntents<Billing>>(
            scope.ServiceProvider.GetRequiredService<IDueIntents<Billing>>()
        );
        Assert.IsType<PostgresContributionSets<Billing>>(
            scope.ServiceProvider.GetRequiredService<IContributionSets<Billing>>()
        );
    }

    [Fact]
    public void Registration_OfRecurrence_ResolvesItsStore()
    {
        using var provider = new ServiceCollection()
            .AddScoped<IDueIntents<RecurrenceDatabase>>(_ => RecurrenceDatabase.DueIntents)
            .AddPostgresRecurrence<RecurrenceDatabase>(RecurrenceDatabase.GenerationTable)
            .BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
        using var scope = provider.CreateScope();

        Assert.NotNull(
            scope.ServiceProvider.GetRequiredService<IRecurringIntents<RecurrenceDatabase>>()
        );
    }

    private sealed class Billing;

    private sealed record Order;

    private sealed record OrderState;
}
