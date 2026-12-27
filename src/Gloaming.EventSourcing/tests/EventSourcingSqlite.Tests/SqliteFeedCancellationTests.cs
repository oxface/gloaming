using System.Data.Common;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The shared cancellations, and those that only Microsoft.Data.Sqlite has: it steps through the rows
// itself, and refuses a cancelled token with a cancellation that doesn't carry it.
public sealed class SqliteFeedCancellationTests(SqliteFixture sqlite)
    : FeedCancellationBehaviour(new SqliteFeedHarness(sqlite))
{
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    private readonly SqliteFeedHarness _harness = new(sqlite);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Read_CancelledAsItsSecondRowFails_ThrowsTheCallersCancellation()
    {
        await using var connection = await FailingAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            RunAsync(
                connection,
                "read",
                () => connection.FailAt(1, caller, afterFirstRow: true),
                caller.Token
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.True(FailingSqliteConnection.Caused(cancelled.InnerException));
    }

    // A lock timeout is a SqliteException too, and a caller who did not cancel must see it.
    [Fact]
    public async Task Read_FailingAtItsSecondRowWithoutCancellation_ThrowsTheDriversException()
    {
        await using var connection = await FailingAsync();

        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            RunAsync(
                connection,
                "read",
                () => connection.FailAt(1, caller: null, afterFirstRow: true),
                Token
            )
        );

        Assert.True(FailingSqliteConnection.Caused(failure));
    }

    // The statement itself succeeds, and the driver refuses the token at the next one with a
    // cancellation that doesn't carry it.
    [Theory]
    [InlineData("project", 1)]
    [InlineData("project", 2)]
    [InlineData("project", 3)]
    [InlineData("project", 4)]
    [InlineData("activate", 1)]
    [InlineData("activate", 2)]
    [InlineData("activate", 3)]
    [InlineData("activate", 4)]
    [InlineData("activate", 5)]
    public async Task Operation_CancelledBetweenTwoStatements_ThrowsTheCallersCancellation(
        string operation,
        int statement
    )
    {
        await using var connection = await FailingAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(
                connection,
                operation,
                () => connection.CancelDuring(statement, caller),
                caller.Token
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    // Two captured events, of which the turn has projected both.
    private async Task<FailingSqliteConnection> FailingAsync()
    {
        string database = await _harness.CreateAsync();
        await _harness.LedgerAsync(database, 1, 10);
        await _harness.LedgerAsync(database, 2, 5);
        await using (var services = _harness.Services(database))
            await _harness
                .Runner(services)
                .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        var connection = new FailingSqliteConnection(database);
        await connection.OpenAsync(Token);
        return connection;
    }

    // Arms the connection when the next statement is the operation's first.
    private async Task RunAsync(
        FailingSqliteConnection connection,
        string operation,
        Action arm,
        CancellationToken token
    )
    {
        await using var transaction = connection.BeginTransaction(deferred: true);
        arm();
        await (
            operation switch
            {
                "read" => _harness.Feed.ReadAsync(
                    connection,
                    transaction,
                    _harness.Start,
                    Limits,
                    token
                ),
                "project" => (Task)
                    _harness.Feed.ProjectNextAsync(
                        transaction,
                        Ledger("v2"),
                        new NoOutput(),
                        Limits,
                        token
                    ),
                _ => _harness.Feed.ActivateAsync(transaction, "ledger", "v1", null, token),
            }
        );
    }

    private sealed class NoOutput : IProjection
    {
        public Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        ) => Task.CompletedTask;
    }
}
