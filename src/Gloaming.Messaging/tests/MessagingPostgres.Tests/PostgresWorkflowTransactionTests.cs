using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The shared cases, and the savepoint around a turn's method, which is PostgreSQL's alone.
public sealed class PostgresWorkflowTransactionTests(PostgreSqlFixture postgres)
    : WorkflowTransactionBehaviour(new PostgresWorkflowHarness(postgres))
{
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

    // The caller cancels as the turn's write finds the savepoint gone. The refusal then arrives inside
    // the cancellation.
    [Theory]
    [InlineData("start")]
    [InlineData("reply")]
    public async Task Turn_WhoseMethodEndsTheSavepointBeforeTheCallerCancels_ThrowsTheCancellationWithTheRefusalInside(
        string operation
    )
    {
        string connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var session = await FailingNpgsqlSession.OpenAsync(connection, Token);
        await using var transaction = await session.BeginAsync(Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        methods.DuringStart = methods.DuringCreated = () =>
        {
            using var ending = session.Connection.CreateCommand();
            ending.CommandText = "COMMIT; BEGIN";
            ending.ExecuteNonQuery();
            session.CancelAt(1, caller);
        };

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            operation == "start"
                ? Runner(methods)
                    .StartAsync(transaction, new(Guid.NewGuid()), new("workspace"), caller.Token)
                : Runner(methods)
                    .HandleReplyAsync(transaction, first.Key, Reply(first, true), caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        var refusal = Assert.IsType<InvalidOperationException>(cancelled.InnerException);
        var missing = Assert.IsType<PostgresException>(refusal.InnerException);
        Assert.Equal(PostgresErrorCodes.InvalidSavepointSpecification, missing.SqlState);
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
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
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
}
