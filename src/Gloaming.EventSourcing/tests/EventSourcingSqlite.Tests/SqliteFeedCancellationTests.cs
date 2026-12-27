using System.Data.Common;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The shared cancellations, and each statement of a feed call by itself.
public sealed class SqliteFeedCancellationTests(SqliteFixture sqlite)
    : FeedCancellationBehaviour(new SqliteFeedHarness(sqlite))
{
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    private readonly SqliteFeedHarness _harness = new(sqlite);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A turn takes the lock, starts and reads the checkpoint, reads the page and advances the
    // checkpoint. An activation takes the lock, reads the checkpoint, the head, the active
    // generation and whether entries follow, and writes the generation. The last value: whether the
    // statement fails after its first row instead of its execution.
    public static TheoryData<string, int, bool> Statements
    {
        get
        {
            var statements = new TheoryData<string, int, bool>
            {
                { "read", 1, false },
                { "read", 1, true },
            };
            for (int statement = 1; statement <= 5; statement++)
                statements.Add("project", statement, false);

            for (int statement = 1; statement <= 6; statement++)
                statements.Add("activate", statement, false);

            return statements;
        }
    }

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Operation_CancelledAsAStatementFails_ThrowsTheCallersCancellation(
        string operation,
        int statement,
        bool afterFirstRow
    )
    {
        await using var connection = await FailingAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FailAtAsync(connection, operation, statement, afterFirstRow, caller)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.True(FailingSqliteConnection.Caused(cancelled.InnerException));
    }

    // A lock timeout is a SqliteException too, and a caller who did not cancel must see it.
    [Theory]
    [MemberData(nameof(Statements))]
    public async Task Operation_FailingAtAStatementWithoutCancellation_ThrowsTheDriversException(
        string operation,
        int statement,
        bool afterFirstRow
    )
    {
        await using var connection = await FailingAsync();

        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            FailAtAsync(connection, operation, statement, afterFirstRow, caller: null)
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

    private Task FailAtAsync(
        FailingSqliteConnection connection,
        string operation,
        int statement,
        bool afterFirstRow,
        CancellationTokenSource? caller
    ) =>
        RunAsync(
            connection,
            operation,
            () => connection.FailAt(statement, caller, afterFirstRow),
            caller?.Token ?? Token
        );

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
