using System.Data.Common;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// Npgsql keeps an ended transaction's connection and returns the same object for the connection's
// next transaction, so only the turn's savepoint shows that its reducer replaced the transaction.
public sealed class FeedReducerTransactionTests(PostgreSqlFixture postgres)
{
    private readonly PostgresFeedHarness harness = new(postgres);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("commit and begin")]
    [InlineData("rollback and begin")]
    [InlineData("COMMIT; BEGIN")]
    [InlineData("ROLLBACK TO SAVEPOINT earlier")]
    [InlineData("RELEASE SAVEPOINT earlier")]
    [InlineData("RELEASE SAVEPOINT gloaming_feed_reducer")]
    public async Task Turn_WhoseReducerEndsTheTransactionOrItsSavepoint_IsRejectedWithoutAdvancing(
        string ending
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        Assert.Null(await TurnAsync(connection, "none"));
        var before = await CheckpointAsync(connection);
        await harness.LedgerAsync(connection, 2, 5);

        var failure = await TurnAsync(connection, ending);

        // Unequal checkpoints would skip the second event, whatever became of its output.
        Assert.Equal(before, await CheckpointAsync(connection));
        Assert.IsType<InvalidOperationException>(failure);
    }

    // The documented limit: the savepoint is still there after a rollback to it, so the turn sees a
    // reducer that wrote nothing.
    [Fact]
    public async Task Turn_WhoseReducerRollsBackToTheTurnsSavepoint_AdvancesWithoutItsOutput()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);

        Assert.Null(
            await TurnAsync(
                connection,
                $"INSERT INTO {harness.Table("ledger_view")} VALUES ('v1', '{StreamId}', 10); ROLLBACK TO SAVEPOINT gloaming_feed_reducer"
            )
        );

        Assert.Equal(0, await harness.CountAsync(connection, harness.Table("ledger_view")));
        Assert.NotEqual(
            FeedCursor.Start(harness.Location.FeedId).Value,
            await CheckpointAsync(connection)
        );
    }

    // The runner saves the staged output after the reducer, in the transaction the reducer began,
    // and must not commit it.
    [Fact]
    public async Task RunnerTurn_WhoseReducerReplacesTheTransaction_IsRejectedAndStoresNoOutput()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        var replacing = new Inline(
            async (database, generation, _, token) =>
            {
                await database.Database.ExecuteSqlRawAsync("COMMIT; BEGIN", token);
                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = 999,
                    }
                );
            }
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Runner(services).ProjectNextAsync(Ledger(), replacing, Limits, Token)
        );

        Assert.Equal(0, await harness.CountAsync(connection, harness.Table("ledger_view")));
        Assert.Equal(
            FeedCursor.Start(harness.Location.FeedId).Value,
            await CheckpointAsync(connection)
        );
    }

    // One direct turn, whose caller commits whatever the turn did.
    private async Task<Exception?> TurnAsync(string connection, string ending)
    {
        await using var session = await harness.OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            Token
        );
        await transaction.SaveAsync("earlier", Token);
        var failure = await Record.ExceptionAsync(() =>
            harness.Feed.ProjectNextAsync(
                transaction,
                Ledger(),
                new EndingReducer(session, ending),
                Limits,
                Token
            )
        );
        try
        {
            await transaction.CommitAsync(Token);
        }
        catch (InvalidOperationException) when (ending is "commit" or "rollback")
        {
            // Npgsql refuses to end a transaction twice.
        }

        return failure;
    }

    private async Task<string?> CheckpointAsync(string connection) =>
        (await harness.ObserveAsync(connection, "ledger", "v1", Token)).Cursor;

    private sealed class EndingReducer(DbConnection session, string ending) : IProjection
    {
        public async Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            if (ending == "none")
                return;

            if (ending.StartsWith("commit", StringComparison.Ordinal))
                await transaction.CommitAsync(cancellationToken);
            else if (ending.StartsWith("rollback", StringComparison.Ordinal))
                await transaction.RollbackAsync(cancellationToken);
            else
            {
                await using var command = session.CreateCommand();
                command.CommandText = ending;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            if (ending.EndsWith("and begin", StringComparison.Ordinal))
                await session.BeginTransactionAsync(
                    System.Data.IsolationLevel.ReadCommitted,
                    cancellationToken
                );
        }
    }
}
