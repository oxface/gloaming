using Gloaming.Messaging.Workflows;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

public sealed class SqlServerWorkflowBehaviour(SqlServerFixture sqlServer)
    : WorkflowBehaviour.ServerWorkflowBehaviour(new SqlServerDatabase(sqlServer))
{
    // The database option lets the isolation cases read under Snapshot.
    protected override string MessagingTablesSql =>
        "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;"
        + SqlServerMessagingSchema.CreateWorkflowTableSql(Processes)
        + SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqlServerMessagingSchema.CreateInboxTableSql(Inbox);

    protected override IWorkflow<TStart, TState> CreateWorkflow<TStore, TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    ) =>
        new SqlServerWorkflow<TStore, TStart, TState>(
            Processes,
            new SqlServerOutbox<TStore>(Outbox),
            definition
        );

    protected override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddSqlServerOutbox<TStore>(Outbox)
            .AddSqlServerInbox<TStore>(Inbox)
            .AddSqlServerInboxProcessor<TStore>(Inbox, new(TimeSpan.FromMilliseconds(1)));

    protected override IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    ) => services.AddSqlServerWorkflow<TStore, TStart, TState>(Processes, definition);
}
