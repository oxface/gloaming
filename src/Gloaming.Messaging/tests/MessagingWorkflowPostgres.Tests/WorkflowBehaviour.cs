using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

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

    // Documented limit: a turn waits for an open start, so two transactions that each start a
    // workflow and then signal the other's wait for each other.
    [Fact]
    public async Task Signals_ForEachOthersOpenStart_DeadlockOneTransaction()
    {
        string connection = await Database();
        var workflow = Runner(new WorkspaceMethods { PauseAtStart = true });
        var firstKey = new WorkflowKey(Guid.NewGuid());
        var secondKey = new WorkflowKey(Guid.NewGuid());
        await using var first = Context(connection);
        await using var second = Context(connection);
        await using var firstTx = await first.Database.BeginTransactionAsync(Token);
        await using var secondTx = await second.Database.BeginTransactionAsync(Token);
        await workflow.StartAsync(firstTx.GetDbTransaction(), firstKey, new("first"), Token);
        await workflow.StartAsync(secondTx.GetDbTransaction(), secondKey, new("second"), Token);

        var firstTurn = SignalOn(firstTx, secondKey);
        await Provider.WaitForBlockedSessionAsync(connection, Token);
        Assert.False(firstTurn.IsCompleted);
        var secondTurn = SignalOn(secondTx, firstKey);

        // The victim's start rolls back with it, so the survivor's signal then finds no workflow.
        Exception?[] failures =
        [
            await Record.ExceptionAsync(() => firstTurn),
            await Record.ExceptionAsync(() => secondTurn),
        ];
        var victim = Assert.Single(failures.OfType<PostgresException>());
        Assert.Equal(PostgresErrorCodes.DeadlockDetected, victim.SqlState);
        Assert.Single(failures.OfType<InvalidDataException>());

        Task SignalOn(IDbContextTransaction transaction, WorkflowKey key) =>
            workflow.SignalAsync(transaction.GetDbTransaction(), key, new RetryRelease(), Token);
    }
}
