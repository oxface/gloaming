using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Messaging.Workflows;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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

    // Documented limit, as for intake: the key-range locks a start holds until its transaction ends
    // can deadlock two transactions that each start workflows in crossing key gaps.
    [Fact]
    public async Task Starts_OfDistinctWorkflowsInCrossingKeyGaps_DeadlockOneTransaction()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        // SQL Server orders GUIDs by their last group first: stored 100 and 200 bound the gaps.
        await Start(connection, methods, Key(100));
        await Start(connection, methods, Key(200));

        await using var first = Context(connection);
        await using var second = Context(connection);
        await using var firstTx = await first.Database.BeginTransactionAsync(Token);
        await using var secondTx = await second.Database.BeginTransactionAsync(Token);
        await StartOn(firstTx, 50);
        await StartOn(secondTx, 150);

        // Each now starts one in the gap the other holds.
        var firstWaiting = StartOn(firstTx, 160);
        await Provider.WaitForBlockedSessionAsync(connection, Token);
        Assert.False(firstWaiting.IsCompleted);
        var secondWaiting = StartOn(secondTx, 60);

        bool firstWon =
            await Task.WhenAny(firstWaiting, secondWaiting) == firstWaiting
                ? firstWaiting.IsCompletedSuccessfully
                : secondWaiting.IsFaulted;
        var victim = await Assert.ThrowsAsync<SqlException>(() =>
            firstWon ? secondWaiting : firstWaiting
        );
        Assert.Equal(1205, victim.Number);
        await (firstWon ? firstWaiting : secondWaiting);
        await (firstWon ? firstTx : secondTx).CommitAsync(Token);
        await (firstWon ? secondTx : firstTx).DisposeAsync();

        // The survivor's two workflows commit beside the stored ones; the victim's roll back.
        await using var observer = Context(connection);
        Assert.Equal(4, await Stored(observer));
        Assert.Equal(4, await Outgoing(observer));

        static WorkflowKey Key(int order) => new(new Guid($"00000000-0000-0000-0000-{order:D12}"));

        Task StartOn(IDbContextTransaction transaction, int order) =>
            Runner(methods)
                .StartAsync(transaction.GetDbTransaction(), Key(order), new("workspace"), Token);
    }
}
