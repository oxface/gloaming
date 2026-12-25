using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The shared competing-writer proofs, plus the classification limit SqlClient sets.
public sealed class SqlServerCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour(new SqlServerDatabase(sqlServer))
{
    // SqlClient leaves DbException.SqlState null, so only the database's own rule recognizes a
    // lost insert here (docs/compatibility.md).
    [Fact]
    public async Task LostCreation_WithoutAClassifier_IsNotAStreamConflictOnSqlServer()
    {
        var failure = await LoseCreationAsync();

        Assert.False(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
    }

    // The limit, not the wish: without a retry strategy EF puts an InvalidOperationException around
    // the victim's failure, so a handler for DbUpdateException does not see it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeveralSaves_OfTheSameStreamsInOppositeOrder_DeadlockWithTheDocumentedChain(
        bool retries
    )
    {
        var (connection, first) = await SeedAsync(Provider);
        Guid second = await OpenLedgerAsync(connection);

        var failure = await DeadlockAsync(
            connection,
            retries,
            (database, saved) => SaveBothAsync(database, saved, first, second),
            (database, saved) => SaveBothAsync(database, saved, second, first)
        );

        AssertChain(
            failure,
            retries,
            typeof(InvalidOperationException),
            typeof(DbUpdateException),
            typeof(SqlException)
        );
        var save = failure as DbUpdateException ?? (DbUpdateException)failure.InnerException!;
        Assert.False(EventStreamConflicts.IsStreamConflict(save), Chain(failure));
        await AssertCommittedAsync(Provider, connection, first, 16, 3);
        await AssertCommittedAsync(Provider, connection, second, 11, 2);

        static async Task SaveBothAsync(
            LedgerDatabase database,
            Func<Task> saved,
            Guid earlier,
            Guid later
        )
        {
            await SaveMoveAsync(database, earlier);
            await saved();
            await SaveMoveAsync(database, later);
        }
    }

    // The header statement is no save, so no DbUpdateException is in its chain.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadStreamChecks_AfterBothAppendsAreSaved_DeadlockWithTheDocumentedChain(
        bool retries
    )
    {
        var (connection, first) = await SeedAsync(Provider);
        Guid second = await OpenLedgerAsync(connection);

        var failure = await DeadlockAsync(
            connection,
            retries,
            (database, saved) => SaveAndCheckAsync(database, saved, first, second),
            (database, saved) => SaveAndCheckAsync(database, saved, second, first)
        );

        AssertChain(failure, retries, typeof(InvalidOperationException), typeof(SqlException));
        await using var fresh = Open(Provider, connection);
        Assert.Equal(4, await fresh.Set<LedgerStream>().SumAsync(row => row.Version, Token));

        static async Task SaveAndCheckAsync(
            LedgerDatabase database,
            Func<Task> saved,
            Guid written,
            Guid read
        )
        {
            var observed = (
                await new LedgerStore(database).GetForWritingAsync(read, cancellationToken: Token)
            )!;
            await SaveMoveAsync(database, written);
            await saved();
            Assert.Equal(1, await ConfirmReadAsync(database, observed));
        }
    }

    // Each writer awaits its second argument once it holds its first lock, and goes on when both
    // do, so the two always deadlock. Returns the victim's failure; the other writer commits.
    private async Task<Exception> DeadlockAsync(
        string connection,
        bool retries,
        params Func<LedgerDatabase, Func<Task>, Task>[] writers
    )
    {
        using var bothSaved = new Barrier(writers.Length);
        var failures = await Task.WhenAll(writers.Select(RunAsync));
        return Assert.Single(failures.OfType<Exception>());

        async Task<Exception?> RunAsync(Func<LedgerDatabase, Func<Task>, Task> writer)
        {
            var options = new DbContextOptionsBuilder<LedgerDatabase>().UseLedger(
                Provider,
                connection
            );
            if (retries)
                options.UseSqlServer(server => server.EnableRetryOnFailure());
            await using var database = new LedgerDatabase(options.Options);
            // The strategy would run the delegate again, so the failure is caught inside it.
            return retries
                ? await database.Database.CreateExecutionStrategy().ExecuteAsync(AttemptAsync)
                : await AttemptAsync();

            async Task<Exception?> AttemptAsync()
            {
                await using var transaction = await database.Database.BeginTransactionAsync(Token);
                try
                {
                    await writer(database, WaitForBothAsync);
                }
                catch (Exception failure) when (failure.GetBaseException() is SqlException)
                {
                    return failure;
                }

                await transaction.CommitAsync(Token);
                return null;
            }
        }

        Task WaitForBothAsync() =>
            Task.Run(() => Assert.True(bothSaved.SignalAndWait(TimeSpan.FromSeconds(30), Token)));
    }

    // The outer type is EF's advice to enable retries, so a retry strategy removes it.
    private static void AssertChain(Exception failure, bool retries, params Type[] withoutRetries)
    {
        var chain = new List<Exception>();
        for (Exception? level = failure; level is not null; level = level.InnerException)
            chain.Add(level);

        Assert.Equal(
            retries ? withoutRetries[1..] : withoutRetries,
            chain.Select(level => level.GetType())
        );
        Assert.Equal(1205, chain.OfType<SqlException>().Single().Number);
    }

    private static async Task SaveMoveAsync(LedgerDatabase database, Guid id)
    {
        await StageMoveAsync(new LedgerStore(database), id, 1);
        await database.SaveChangesAsync(Token);
    }
}
