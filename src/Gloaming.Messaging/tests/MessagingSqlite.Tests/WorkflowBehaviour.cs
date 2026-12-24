using System.Data.Common;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

// The workflow suite's database files; the storage suite creates its own.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.Messaging.Sqlite.Tests;

// The provided tables live in the connection's main database.
public sealed partial class SqliteWorkflowBehaviour(SqliteFixture sqlite)
    : WorkflowBehaviour.WorkflowBehaviour(new SqliteDatabase(sqlite), "main")
{
    protected override string MessagingTablesSql =>
        SqliteMessagingSchema.CreateWorkflowTableSql(Processes)
        + SqliteMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqliteMessagingSchema.CreateInboxTableSql(Inbox);

    protected override IWorkflow<TStart, TState> CreateWorkflow<TStore, TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    ) =>
        new SqliteWorkflow<TStore, TStart, TState>(
            Processes,
            new SqliteOutbox<TStore>(Outbox),
            definition
        );

    protected override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddSqliteOutbox<TStore>(Outbox)
            .AddSqliteInbox<TStore>(Inbox)
            .AddSqliteInboxProcessor<TStore>(Inbox, TimeSpan.FromMilliseconds(1));

    protected override IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    ) => services.AddSqliteWorkflow<TStore, TStart, TState>(Processes, definition);

    // SQLite: outcome only. A waiting writer is inside a driver call, which no query shows, so the
    // shared cases prove what the second operation answers, not that it waited. That it waits is
    // proved by Turn_InADeferredTransactionBesideAnOpenTurn_FailsBeforeItsMethodRuns.
    protected override Task WaitUntilBlocked(string connection, Task competitor) =>
        Task.CompletedTask;

    // A deferred transaction holds no lock when it begins, so the turn itself takes the write lock,
    // before it reads the row. Reading first would run the method on a row another turn is changing.
    [Fact]
    public async Task Turn_InADeferredTransactionBesideAnOpenTurn_FailsBeforeItsMethodRuns()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var open = Context(connection);
        await using var tx = await open.Database.BeginTransactionAsync(Token);
        await Runner(methods)
            .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token);
        await using var competitor = new SqliteConnection(Provider.WithWriterWait(connection, 1));
        await competitor.OpenAsync(Token);
        await using var deferred = competitor.BeginTransaction(deferred: true);
        var excluded = await Assert.ThrowsAnyAsync<DbException>(() =>
            Runner(methods).HandleReplyAsync(deferred, first.Key, Reply(first, true), Token)
        );
        Assert.True(Provider.IsWriterExcluded(excluded), excluded.ToString());
        Assert.Equal(1, methods.Invocations.Count(name => name == "created"));
    }
}
