using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using Npgsql;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The shared competing-writer proofs, plus the SQLSTATE rules EventStreamConflicts applies. 40001
// and 40P01 are PostgreSQL's serialization-failure and deadlock codes, and only Npgsql's
// exceptions can be built carrying them.
public sealed class PostgresCompetingWriterTests(PostgreSqlFixture postgres)
    : CompetingWriterBehaviour(new PostgreSqlDatabase(postgres))
{
    // Npgsql reports SQLSTATE 23505, so the overload without a classifier recognizes a lost insert.
    [Fact]
    public async Task LostCreation_WithoutAClassifier_IsAStreamConflictOnPostgres()
    {
        var failure = await LoseCreationAsync();

        Assert.True(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
    }

    // 40001 and 40P01 stay excluded wherever they sit in the inner chain, including beneath a
    // DbException wrapper that carries no SQLSTATE. The 23514 rows keep the concurrency answer.
    [Theory]
    [InlineData("40001", "direct", false)]
    [InlineData("40P01", "direct", false)]
    [InlineData("40001", "ordinary", false)]
    [InlineData("40P01", "ordinary", false)]
    [InlineData("40001", "stateless", false)]
    [InlineData("40P01", "stateless", false)]
    [InlineData("23514", "direct", true)]
    [InlineData("23514", "stateless", true)]
    public void ConcurrencyFailure_WrappingASqlState_IsAStreamConflictExceptFor40001And40P01(
        string sqlState,
        string wrapper,
        bool conflict
    )
    {
        using var database = Open(Provider, Provider.UnreachableConnection);
        database.Add(new LedgerStream { Id = Guid.NewGuid(), StreamType = "ledger" });
        var entries = database
            .GetService<IUpdateAdapterFactory>()
            .Create()
            .GetEntriesToSave()
            .ToArray();
        var cause = new PostgresException("injected", "ERROR", "ERROR", sqlState);
        Exception inner = wrapper switch
        {
            "ordinary" => new InvalidOperationException("wrapper", cause),
            "stateless" => new NpgsqlException("wrapper", cause),
            _ => cause,
        };
        if (wrapper == "stateless")
            Assert.Null(Assert.IsType<NpgsqlException>(inner).SqlState);

        var failure = new DbUpdateConcurrencyException("injected", inner, entries);

        Assert.Same(cause, failure.GetBaseException());
        Assert.IsType<LedgerStream>(Assert.Single(failure.Entries).Entity);
        Assert.Equal(conflict, EventStreamConflicts.IsStreamConflict(failure));
    }

    // The limit, not the wish: two saves in one transaction take the headers in the caller's order.
    [Fact]
    public async Task SeveralSaves_OfTheSameStreamsInOppositeOrder_DeadlockWithoutAStreamConflict()
    {
        var (connection, first) = await SeedAsync(Provider);
        Guid second = await OpenLedgerAsync(connection);
        await using var one = Open(Provider, connection);
        await using var two = Open(Provider, connection);
        await using var oneTransaction = await one.Database.BeginTransactionAsync(Token);
        await using var twoTransaction = await two.Database.BeginTransactionAsync(Token);
        await SaveMoveAsync(one, first);
        await SaveMoveAsync(two, second);
        var oneSecond = SaveMoveAsync(one, second);
        await Provider.WaitForBlockedSessionAsync(connection, Token);

        var twoSecond = SaveMoveAsync(two, first);

        await AssertOneDeadlocksAsync((oneSecond, oneTransaction), (twoSecond, twoTransaction));
        await AssertCommittedAsync(Provider, connection, first, 16, 3);
        await AssertCommittedAsync(Provider, connection, second, 11, 2);
    }

    // With the feed installed a fixed stream order does not help: the first save holds the feed's
    // head until commit, so a writer that has locked only the second stream waits for the head.
    [Fact]
    public async Task SeveralSaves_WithTheFeedInstalled_DeadlockWithAWriterOfOneOfTheStreams()
    {
        var (connection, first) = await SeedAsync(Provider);
        Guid second = await OpenLedgerAsync(connection);
        await InstallFeedAsync(connection);
        await using var one = Open(Provider, connection);
        await using var two = Open(Provider, connection);
        await using var oneTransaction = await one.Database.BeginTransactionAsync(Token);
        await using var twoTransaction = await two.Database.BeginTransactionAsync(Token);
        await SaveMoveAsync(one, first);
        var only = SaveMoveAsync(two, second);
        await Provider.WaitForBlockedSessionAsync(connection, Token);

        var oneSecond = SaveMoveAsync(one, second);

        await AssertOneDeadlocksAsync((oneSecond, oneTransaction), (only, twoTransaction));
    }

    // Why the README runs the header statement before the append's save: with the feed installed a
    // saved append holds the feed's head, which the other stream's writer waits for.
    [Fact]
    public async Task ReadStreamCheck_AfterTheAppendIsSavedWithTheFeed_DeadlocksWithAWriterOfThatStream()
    {
        var (connection, read) = await SeedAsync(Provider);
        Guid written = await OpenLedgerAsync(connection);
        await InstallFeedAsync(connection);
        await using var deciding = Open(Provider, connection);
        await using var other = Open(Provider, connection);
        await using var transaction = await deciding.Database.BeginTransactionAsync(Token);
        await using var otherTransaction = await other.Database.BeginTransactionAsync(Token);
        // The later waiter closes the cycle, so with these timeouts it is always the victim.
        await deciding.Database.ExecuteSqlAsync($"SET LOCAL deadlock_timeout = '100ms'", Token);
        await other.Database.ExecuteSqlAsync($"SET LOCAL deadlock_timeout = '1min'", Token);
        var store = new LedgerStore(deciding);
        var observed = (await store.GetForWritingAsync(read, cancellationToken: Token))!;
        await StageMoveAsync(store, written, 1);
        await deciding.SaveChangesAsync(Token);
        var writing = SaveMoveAsync(other, read);
        await Provider.WaitForBlockedSessionAsync(connection, Token);

        // The statement is no save, so its deadlock is not a DbUpdateException.
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            ConfirmReadAsync(deciding, observed)
        );
        Assert.Equal(PostgresErrorCodes.DeadlockDetected, failure.SqlState);
        await transaction.RollbackAsync(Token);
        await writing;
        await otherTransaction.CommitAsync(Token);
        await AssertCommittedAsync(Provider, connection, read, 16, 3);
        await AssertCommittedAsync(Provider, connection, written, 10, 1);
    }

    // Each transaction appends to the stream that the other one only read.
    [Fact]
    public async Task ReadStreamChecks_OfEachOthersAppendedStreams_LetOnlyOneCommit()
    {
        var (connection, first) = await SeedAsync(Provider);
        Guid second = await OpenLedgerAsync(connection);
        await using var one = Open(Provider, connection);
        await using var two = Open(Provider, connection);
        await using var oneTransaction = await one.Database.BeginTransactionAsync(Token);
        await using var twoTransaction = await two.Database.BeginTransactionAsync(Token);
        var oneStore = new LedgerStore(one);
        var twoStore = new LedgerStore(two);
        var oneRead = (await oneStore.GetForWritingAsync(first, cancellationToken: Token))!;
        var twoRead = (await twoStore.GetForWritingAsync(second, cancellationToken: Token))!;
        await StageMoveAsync(oneStore, second, 1);
        await StageMoveAsync(twoStore, first, 1);
        Assert.Equal(1, await ConfirmReadAsync(one, oneRead));
        Assert.Equal(1, await ConfirmReadAsync(two, twoRead));
        var oneSave = one.SaveChangesAsync(Token);
        await Provider.WaitForBlockedSessionAsync(connection, Token);

        var twoSave = two.SaveChangesAsync(Token);

        await AssertOneDeadlocksAsync((oneSave, oneTransaction), (twoSave, twoTransaction));
        await using var fresh = Open(Provider, connection);
        Assert.Equal(4, await fresh.Set<LedgerStream>().SumAsync(row => row.Version, Token));
    }

    private async Task InstallFeedAsync(string connection)
    {
        var source = new EventFeedSource(
            "ledger",
            "ledger",
            "events",
            [
                new("event_id", EventFeedColumnType.Uuid),
                new("stream_id", EventFeedColumnType.Uuid),
                new("stream_version", EventFeedColumnType.WholeNumber),
                new("payload", EventFeedColumnType.Json),
            ],
            ["stream_id"],
            "stream_version",
            ["event_id"]
        );
        string script = PostgresEventFeedSchema.CreateFeedSql(
            new("feed", Guid.NewGuid()),
            [source]
        );
        await ExecuteAsync(Provider, connection, $"BEGIN; CREATE SCHEMA feed; {script} COMMIT;");
    }

    private static async Task SaveMoveAsync(LedgerDatabase database, Guid id)
    {
        await StageMoveAsync(new LedgerStore(database), id, 1);
        await database.SaveChangesAsync(Token);
    }

    // PostgreSQL picks the victim. EF rolls its failed save back to a savepoint, which frees that
    // save's locks; those of an earlier save stay until the victim's transaction ends. So either
    // task can end first.
    private static async Task AssertOneDeadlocksAsync(
        params (Task Save, IDbContextTransaction Transaction)[] writers
    )
    {
        var ended = await Task.WhenAny(writers.Select(writer => writer.Save));
        var victim = writers.Single(writer =>
            ended.IsFaulted ? writer.Save == ended : writer.Save != ended
        );
        var survivor = writers.Single(writer => writer != victim);
        var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() => victim.Save);
        Assert.Equal(
            PostgresErrorCodes.DeadlockDetected,
            Assert.IsType<PostgresException>(failure.InnerException).SqlState
        );
        Assert.False(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
        await victim.Transaction.RollbackAsync(Token);
        await survivor.Save;
        await survivor.Transaction.CommitAsync(Token);
    }
}
