using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// The provided tables live in the connection's main database.
internal sealed class SqliteWorkflowHarness(SqliteFixture sqlite)
    : WorkflowHarness(new SqliteDatabase(sqlite), "main")
{
    public override string MessagingTablesSql =>
        SqliteMessagingSchema.CreateWorkflowTableSql(Processes)
        + SqliteMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqliteMessagingSchema.CreateInboxTableSql(Inbox);

    public override IWorkflow<TStart, TState> CreateWorkflow<TStore, TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    ) =>
        new SqliteWorkflow<TStore, TStart, TState>(
            Processes,
            new SqliteOutbox<TStore>(Outbox),
            definition
        );

    public override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddSqliteOutbox<TStore>(Outbox)
            .AddSqliteInbox<TStore>(Inbox)
            .AddSqliteInboxProcessor<TStore>(Inbox, TimeSpan.FromMilliseconds(1));

    public override IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    ) => services.AddSqliteWorkflow<TStore, TStart, TState>(Processes, definition);

    // SQLite: outcome only. A waiting writer is inside a driver call, which no query shows, so the
    // shared cases prove what the second operation answers, not that it waited. That it waits is
    // proved by Turn_InADeferredTransactionBesideAnOpenTurn_FailsBeforeItsMethodRuns.
    public override Task WaitUntilBlocked(string connection, Task competitor) => Task.CompletedTask;
}
