using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Two transactions that each hold a stream's header and then need the other's. The database ends
// one of them, and the other commits. A deadlock is no stream conflict, and what reports it
// differs: each database states the exceptions that the package README lists for it.
public abstract class DeadlockBehaviour(TestDatabase provider) : CompetingWriterProof(provider)
{
    // The victim's exceptions, from the outermost to the database's own: of a failed save, and of
    // the consumer's header statement, which is no save.
    protected abstract Type[] FailedSave { get; }
    protected abstract Type[] FailedStatement { get; }

    protected abstract bool IsDeadlock(DbException exception);

    // The limit, not the wish: two saves in one transaction take the headers in the caller's order.
    [Fact]
    public async Task SeveralSaves_OfTheSameStreamsInOppositeOrder_DeadlockWithoutAStreamConflict()
    {
        var failure = await DeadlockSeveralSavesAsync();

        AssertDeadlockedSave(failure, FailedSave);
    }

    // In the order that the README advises: each transaction checks the stream that it only read,
    // and then saves its append to the stream that the other one checked.
    [Fact]
    public async Task ReadStreamChecks_BeforeTheAppendsAreSaved_DeadlockInASaveAndLetOnlyOneCommit()
    {
        var failure = await DeadlockCrossedDecisionsAsync(
            async (database, observed, meet) =>
            {
                Assert.Equal(1, await ConfirmReadAsync(database, observed));
                await meet();
                await database.SaveChangesAsync(Token);
            }
        );

        AssertDeadlockedSave(failure, FailedSave);
    }

    [Fact]
    public async Task ReadStreamChecks_AfterTheAppendsAreSaved_DeadlockInTheStatementAndLetOnlyOneCommit()
    {
        var failure = await DeadlockChecksAfterSavesAsync();

        AssertDeadlock(failure, FailedStatement);
    }

    // Returns the victim's failure once only the other transaction's append is committed.
    protected Task<Exception> DeadlockChecksAfterSavesAsync(
        Action<DbContextOptionsBuilder>? configure = null
    ) =>
        DeadlockCrossedDecisionsAsync(
            async (database, observed, meet) =>
            {
                await database.SaveChangesAsync(Token);
                await meet();
                Assert.Equal(1, await ConfirmReadAsync(database, observed));
            },
            configure
        );

    // Each transaction saves a move of one stream and then of the other, in opposite orders.
    // Returns the victim's failure once the other one's moves are committed.
    protected async Task<Exception> DeadlockSeveralSavesAsync(
        Action<DbContextOptionsBuilder>? configure = null
    )
    {
        var (connection, first) = await SeedAsync(Provider);
        Guid second = await OpenLedgerAsync(connection);

        var failure = await DeadlockAsync(
            connection,
            configure,
            (database, meet) => SaveBothAsync(database, meet, first, second),
            (database, meet) => SaveBothAsync(database, meet, second, first)
        );

        await AssertCommittedAsync(Provider, connection, first, 16, 3);
        await AssertCommittedAsync(Provider, connection, second, 11, 2);
        return failure;

        static async Task SaveBothAsync(
            LedgerDatabase database,
            Func<Task> meet,
            Guid earlier,
            Guid later
        )
        {
            await SaveMoveAsync(database, earlier);
            await meet();
            await SaveMoveAsync(database, later);
        }
    }

    protected static async Task SaveMoveAsync(LedgerDatabase database, Guid id)
    {
        await StageMoveAsync(new LedgerStore(database), id, 1);
        await database.SaveChangesAsync(Token);
    }

    // A caller that retries a lost race for a stream must not take the deadlock for one.
    protected void AssertDeadlockedSave(Exception failure, params Type[] expected)
    {
        AssertDeadlock(failure, expected);
        var save = Levels(failure).OfType<DbUpdateException>().Single();
        Assert.False(EventStreamConflicts.IsStreamConflict(save), Chain(failure));
    }

    protected void AssertDeadlock(Exception failure, params Type[] expected)
    {
        var levels = Levels(failure).ToArray();
        Assert.Equal(expected, levels.Select(level => level.GetType()));
        Assert.True(IsDeadlock(levels.OfType<DbException>().Single()), Chain(failure));
    }

    // Each transaction stages an append to the stream that the other one only read, and then
    // decides. Returns the victim's failure once only the other one's append is committed.
    private async Task<Exception> DeadlockCrossedDecisionsAsync(
        Func<LedgerDatabase, Ledger, Func<Task>, Task> decide,
        Action<DbContextOptionsBuilder>? configure = null
    )
    {
        var (connection, first) = await SeedAsync(Provider);
        Guid second = await OpenLedgerAsync(connection);

        var failure = await DeadlockAsync(
            connection,
            configure,
            (database, meet) => StageAndDecideAsync(database, meet, first, second),
            (database, meet) => StageAndDecideAsync(database, meet, second, first)
        );

        await using var fresh = Open(Provider, connection);
        Assert.Equal(4, await fresh.Set<LedgerStream>().SumAsync(row => row.Version, Token));
        return failure;

        async Task StageAndDecideAsync(
            LedgerDatabase database,
            Func<Task> meet,
            Guid read,
            Guid written
        )
        {
            var store = new LedgerStore(database);
            var observed = (await store.GetForWritingAsync(read, cancellationToken: Token))!;
            await StageMoveAsync(store, written, 1);
            await meet();
            await decide(database, observed, meet);
        }
    }

    // Each writer awaits its second argument once it holds its first lock, and goes on when both
    // do, so the two always deadlock. Returns the victim's failure; the other writer commits.
    private async Task<Exception> DeadlockAsync(
        string connection,
        Action<DbContextOptionsBuilder>? configure,
        params Func<LedgerDatabase, Func<Task>, Task>[] writers
    )
    {
        using var meeting = new Barrier(writers.Length);
        var failures = await Task.WhenAll(writers.Select(RunAsync));
        return Assert.Single(failures.OfType<Exception>());

        async Task<Exception?> RunAsync(Func<LedgerDatabase, Func<Task>, Task> writer)
        {
            var options = new DbContextOptionsBuilder<LedgerDatabase>().UseLedger(
                Provider,
                connection
            );
            configure?.Invoke(options);
            await using var database = new LedgerDatabase(options.Options);
            // A retry strategy would run the delegate again, so the failure is caught inside it.
            return await database
                .Database.CreateExecutionStrategy()
                .ExecuteAsync(async () =>
                {
                    await using var transaction = await database.Database.BeginTransactionAsync(
                        Token
                    );
                    try
                    {
                        await writer(database, MeetAsync);
                    }
                    catch (Exception failure) when (failure.GetBaseException() is DbException)
                    {
                        return failure;
                    }

                    await transaction.CommitAsync(Token);
                    return null;
                });
        }

        Task MeetAsync() =>
            Task.Run(() => Assert.True(meeting.SignalAndWait(TimeSpan.FromSeconds(30), Token)));
    }

    private static IEnumerable<Exception> Levels(Exception failure)
    {
        for (Exception? level = failure; level is not null; level = level.InnerException)
            yield return level;
    }
}
