using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The shared deadlocks, plus those that only the feed's head causes.
public sealed class PostgresDeadlockTests(PostgreSqlFixture postgres)
    : DeadlockBehaviour(new PostgreSqlDatabase(postgres))
{
    protected override Type[] FailedSave =>
        [typeof(DbUpdateConcurrencyException), typeof(PostgresException)];

    protected override Type[] FailedStatement => [typeof(PostgresException)];

    protected override bool IsDeadlock(DbException exception) =>
        exception.SqlState == PostgresErrorCodes.DeadlockDetected;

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
