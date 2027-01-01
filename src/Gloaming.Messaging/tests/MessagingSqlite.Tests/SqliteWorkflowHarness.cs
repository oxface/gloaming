using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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

    // The provider has no EnableRetryOnFailure, so this is a strategy of the consumer's own.
    public override void SetRetries(DbContextOptionsBuilder options, int maxRetryCount) =>
        options.UseSqlite(provider =>
            provider.ExecutionStrategy(dependencies => new BusyRetries(dependencies, maxRetryCount))
        );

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

    private sealed class BusyRetries(ExecutionStrategyDependencies dependencies, int maxRetryCount)
        : ExecutionStrategy(dependencies, maxRetryCount, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) =>
            exception is SqliteException { SqliteErrorCode: 5 };
    }
}
