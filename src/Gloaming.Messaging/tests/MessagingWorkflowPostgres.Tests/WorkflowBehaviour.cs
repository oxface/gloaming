using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.Workflows;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

public sealed partial class PostgresWorkflowBehaviour(PostgreSqlFixture postgres)
    : WorkflowBehaviour.ServerWorkflowBehaviour(new PostgreSqlDatabase(postgres))
{
    protected override string MessagingTablesSql =>
        PostgresMessagingSchema.CreateWorkflowTableSql(Processes)
        + PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
        + PostgresMessagingSchema.CreateInboxTableSql(Inbox);

    protected override IWorkflow<TStart, TState> CreateWorkflow<TStore, TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    ) =>
        new PostgresWorkflow<TStore, TStart, TState>(
            Processes,
            new PostgresOutbox<TStore>(Outbox),
            definition
        );

    protected override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddPostgresOutbox<TStore>(Outbox)
            .AddPostgresInbox<TStore>(Inbox)
            .AddPostgresInboxProcessor<TStore>(Inbox, new(TimeSpan.FromMilliseconds(1)));

    protected override IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    ) => services.AddPostgresWorkflow<TStore, TStart, TState>(Processes, definition);
}
