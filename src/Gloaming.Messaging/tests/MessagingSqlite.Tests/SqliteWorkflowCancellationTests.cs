using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The shared cancellations, and a token that Microsoft.Data.Sqlite refuses between two statements of a
// turn, which takes the lock, reads the row, writes it and enqueues its request.
public sealed class SqliteWorkflowCancellationTests(SqliteFixture sqlite)
    : WorkflowCancellationBehaviour(new SqliteWorkflowHarness(sqlite))
{
    // The statement itself succeeds, and the driver refuses the token at the next one with a
    // cancellation that doesn't carry it.
    [Theory]
    [InlineData("start", 1)]
    [InlineData("start", 2)]
    [InlineData("start", 3)]
    [InlineData("reply", 1)]
    [InlineData("reply", 2)]
    [InlineData("reply", 3)]
    public async Task Operation_CancelledBetweenTwoStatements_ThrowsTheCallersCancellation(
        string operation,
        int statement
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(operation, statement, caller)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    private async Task RunAsync(string operation, int statement, CancellationTokenSource caller)
    {
        string database = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(database, methods, new(Guid.NewGuid()));
        await using var connection = new FailingSqliteConnection(database);
        await connection.OpenAsync(Token);
        await using var transaction = connection.BeginTransaction(deferred: true);
        connection.CancelDuring(statement, caller);
        await (
            operation == "start"
                ? Runner(methods)
                    .StartAsync(transaction, new(Guid.NewGuid()), new("workspace"), caller.Token)
                : Runner(methods)
                    .HandleReplyAsync(transaction, started.Key, Reply(started, true), caller.Token)
        );
    }
}
