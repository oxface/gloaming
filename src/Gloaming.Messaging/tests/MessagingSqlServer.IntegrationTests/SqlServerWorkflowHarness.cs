using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

internal sealed class SqlServerWorkflowHarness(SqlServerFixture sqlServer)
    : WorkflowHarness(new SqlServerDatabase(sqlServer))
{
    // The database option lets the isolation cases read under Snapshot.
    public override string MessagingTablesSql =>
        "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;"
        + SqlServerMessagingSchema.CreateWorkflowTableSql(Processes)
        + SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqlServerMessagingSchema.CreateInboxTableSql(Inbox);

    public override void SetRetries(DbContextOptionsBuilder options, int maxRetryCount) =>
        options.UseSqlServer(provider => provider.EnableRetryOnFailure(maxRetryCount));

    public override IWorkflow<TStart, TState> CreateWorkflow<TStore, TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    ) =>
        new SqlServerWorkflow<TStore, TStart, TState>(
            Processes,
            new SqlServerOutbox<TStore>(Outbox),
            definition
        );

    public override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddSqlServerOutbox<TStore>(Outbox)
            .AddSqlServerInbox<TStore>(Inbox)
            .AddSqlServerInboxProcessor<TStore>(Inbox, TimeSpan.FromMilliseconds(1));

    public override IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    ) => services.AddSqlServerWorkflow<TStore, TStart, TState>(Processes, definition);
}
