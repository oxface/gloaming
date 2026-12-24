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
            .AddPostgresInboxProcessor<TStore>(Inbox, TimeSpan.FromMilliseconds(1));

    protected override IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    ) => services.AddPostgresWorkflow<TStore, TStart, TState>(Processes, definition);

    // The repeated start runs no method. A savepoint it left would answer for the turn's own.
    [Theory]
    [InlineData("ROLLBACK TO SAVEPOINT earlier")]
    [InlineData("RELEASE SAVEPOINT earlier")]
    [InlineData("RELEASE SAVEPOINT gloaming_workflow_method")]
    [InlineData("COMMIT; BEGIN")]
    public async Task Reply_WhoseMethodEndsTheTurnsSavepoint_FailsAndLeavesTheRequestPending(
        string sql
    )
    {
        string connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(methods)
                .StartAsync(tx.GetDbTransaction(), first.Key, new("workspace"), Token);
            await tx.CreateSavepointAsync("earlier", Token);
            methods.DuringCreated = () => db.Database.ExecuteSqlRaw(sql);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(methods)
                    .HandleReplyAsync(tx.GetDbTransaction(), first.Key, Reply(first, true), Token)
            );
            await tx.CommitAsync(Token);
        }

        Assert.Equal(["start", "created"], methods.Invocations);
        await AssertStored(connection, methods, first.Key, first, 1);
    }

    // PostgreSQL refuses to release a savepoint that is not there, so one release at the end finds
    // what any of the calls left.
    [Fact]
    public async Task TurnsSavepoint_AfterCallsThatWriteNothing_IsNotLeftOpen()
    {
        string connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var reply = Reply(first, true);
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var transaction = tx.GetDbTransaction();
        var workflow = Runner(methods);

        await workflow.StartAsync(transaction, first.Key, new("workspace"), Token);
        await workflow.HandleReplyAsync(transaction, first.Key, reply, Token);
        await workflow.HandleReplyAsync(transaction, first.Key, reply, Token);
        var missing = first with { Key = new(Guid.NewGuid()) };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            workflow.HandleReplyAsync(transaction, missing.Key, Reply(missing, true), Token)
        );

        // An equal start commits while this one's method runs, so this one inserts nothing.
        var contested = new WorkflowKey(Guid.NewGuid());
        WorkflowSnapshot<WorkspaceState>? winner = null;
        methods.DuringStart = () =>
            winner = Task.Run(() => Start(connection, new(), contested)).GetAwaiter().GetResult();
        var answer = await workflow.StartAsync(transaction, contested, new("workspace"), Token);
        Assert.NotNull(winner);
        Assert.Equal(winner, answer);

        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            tx.ReleaseSavepointAsync("gloaming_workflow_method", Token)
        );
        Assert.Equal(PostgresErrorCodes.InvalidSavepointSpecification, refused.SqlState);
    }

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
