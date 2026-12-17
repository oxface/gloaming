using Gloaming.Messaging.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

public sealed class PostgresWorkflowBehaviour(PostgreSqlFixture postgres)
    : WorkflowBehaviour.WorkflowBehaviour(new PostgreSqlDatabase(postgres))
{
    protected override string MessagingTablesSql =>
        PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
        + PostgresMessagingSchema.CreateInboxTableSql(Inbox);

    protected override IOutbox<TStore> CreateOutbox<TStore>() => new PostgresOutbox<TStore>(Outbox);

    protected override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddPostgresOutbox<TStore>(Outbox)
            .AddPostgresInbox<TStore>(Inbox)
            .AddPostgresInboxProcessor<TStore>(Inbox, new(TimeSpan.FromMilliseconds(1)));
}
