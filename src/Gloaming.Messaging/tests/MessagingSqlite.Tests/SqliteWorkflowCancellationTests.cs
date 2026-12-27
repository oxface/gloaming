using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The shared cancellations, and each statement of a workflow call by itself.
public sealed class SqliteWorkflowCancellationTests(SqliteFixture sqlite)
    : WorkflowCancellationBehaviour(new SqliteWorkflowHarness(sqlite))
{
    // A turn takes the lock, reads the row, writes it and enqueues its request.
    public static TheoryData<string, int> Statements =>
        new()
        {
            { "start", 1 },
            { "start", 2 },
            { "start", 3 },
            { "start", 4 },
            { "reply", 1 },
            { "reply", 2 },
            { "reply", 3 },
            { "reply", 4 },
            { "read", 1 },
        };

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Operation_CancelledAsAStatementFails_ThrowsTheCallersCancellation(
        string operation,
        int statement
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FailAtAsync(operation, statement, caller)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.True(FailingSqliteConnection.Caused(cancelled.InnerException));
    }

    // A lock timeout is a SqliteException too, and a caller who did not cancel must see it.
    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Operation_FailingAtAStatementWithoutCancellation_ThrowsTheDriversException(
        string operation,
        int statement
    )
    {
        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            FailAtAsync(operation, statement, caller: null)
        );

        Assert.True(FailingSqliteConnection.Caused(failure));
    }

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
            RunAsync(
                operation,
                connection => connection.CancelDuring(statement, caller),
                caller.Token
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    private Task FailAtAsync(string operation, int statement, CancellationTokenSource? caller) =>
        RunAsync(
            operation,
            connection => connection.FailAt(statement, caller),
            caller?.Token ?? Token
        );

    // Arms the connection when the next statement is the operation's first.
    private async Task RunAsync(
        string operation,
        Action<FailingSqliteConnection> arm,
        CancellationToken token
    )
    {
        string database = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(database, methods, new(Guid.NewGuid()));
        await using var connection = new FailingSqliteConnection(database);
        await connection.OpenAsync(Token);
        await using var transaction = connection.BeginTransaction(deferred: true);
        arm(connection);
        await (
            operation switch
            {
                "start" => Runner(methods)
                    .StartAsync(transaction, new(Guid.NewGuid()), new("workspace"), token),
                "reply" => Runner(methods)
                    .HandleReplyAsync(transaction, started.Key, Reply(started, true), token),
                _ => (Task)Runner(methods).ReadAsync(transaction, started.Key, token),
            }
        );
    }
}
