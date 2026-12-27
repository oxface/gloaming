using System.Data.Common;
using Gloaming.Tests.Infrastructure;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

// Each statement of a feed call by itself, which the database fails after the caller cancelled. The
// parameter has how many statements each operation runs.
public abstract class FeedStatementBehaviour(
    FeedHarness harness,
    IReadOnlyDictionary<string, int> statements
)
{
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Operations { get; } = new("read", "project", "activate");

    // Opens a session to the database that fails a chosen statement.
    protected abstract Task<FailingSession> OpenFailingAsync(string connection);

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Operation_CancelledAsAStatementFails_ThrowsTheCallersCancellationAndWritesNothing(
        string operation
    )
    {
        string database = await CreateProjectedAsync();
        var before = await RowsAsync(database);

        for (int statement = 1; statement <= statements[operation]; statement++)
        {
            await using var session = await OpenFailingAsync(database);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

            var thrown = await FailAtAsync(session, operation, statement, caller);

            string at = $"{operation}, statement {statement}: {thrown}";
            Assert.True(thrown?.GetType() == typeof(OperationCanceledException), at);
            var cancelled = (OperationCanceledException)thrown;
            Assert.True(caller.Token == cancelled.CancellationToken, at);
            Assert.True(session.Caused(cancelled.InnerException), at);
        }

        Assert.Equal(before, await RowsAsync(database));
    }

    // A lock timeout is a DbException too, and a caller who did not cancel must see it.
    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Operation_FailingAtAStatementWithoutCancellation_ThrowsTheDriversException(
        string operation
    )
    {
        string database = await CreateProjectedAsync();

        for (int statement = 1; statement <= statements[operation]; statement++)
        {
            await using var session = await OpenFailingAsync(database);

            var thrown = await FailAtAsync(session, operation, statement, caller: null);

            Assert.True(session.Caused(thrown), $"{operation}, statement {statement}: {thrown}");
        }

        // The operation has no further statement, which the cases above would leave out.
        await using var last = await OpenFailingAsync(database);
        Assert.Null(await FailAtAsync(last, operation, statements[operation] + 1, caller: null));
    }

    // Two captured events, both of which a turn has projected.
    private async Task<string> CreateProjectedAsync()
    {
        string database = await harness.CreateAsync();
        await harness.LedgerAsync(database, 1, 10);
        await harness.LedgerAsync(database, 2, 5);
        await using var services = harness.Services(database);
        await harness.Runner(services).ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        return database;
    }

    private async Task<List<string>> RowsAsync(string database)
    {
        await using var connection = await harness.OpenAsync(database);
        return await StoredRows.ReadAsync(
            connection,
            [
                harness.FeedTable("feed_head"),
                harness.FeedTable("feed_entries"),
                harness.FeedTable("projection_checkpoints"),
                harness.FeedTable("projection_active"),
            ],
            Token
        );
    }

    private async Task<Exception?> FailAtAsync(
        FailingSession session,
        string operation,
        int statement,
        CancellationTokenSource? caller
    )
    {
        var token = caller?.Token ?? Token;
        await using var transaction = await session.BeginAsync(Token);
        session.FailAt(statement, caller);
        var thrown = await Record.ExceptionAsync(() =>
            operation switch
            {
                "read" => harness.Feed.ReadAsync(
                    session.Connection,
                    transaction,
                    harness.Start,
                    Limits,
                    token
                ),
                "project" => harness.Feed.ProjectNextAsync(
                    transaction,
                    Ledger("v2"),
                    new NoOutput(),
                    Limits,
                    token
                ),
                _ => (Task)harness.Feed.ActivateAsync(transaction, "ledger", "v1", null, token),
            }
        );
        // The rollback runs.
        session.FailAt(0, caller: null);
        return thrown;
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
