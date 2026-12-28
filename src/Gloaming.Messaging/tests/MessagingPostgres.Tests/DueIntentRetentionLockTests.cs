using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.Postgres.Tests;

// Which occurrences a batch of due-intent retention locks, beside other sessions that hold some or
// want some. A lock wait fails by itself after the session's lock_timeout (55P03), so that a slow
// run is not taken for a blocked one.
public sealed class DueIntentRetentionLockTests(PostgreSqlFixture postgres)
    : SchedulingSuite<BillingStore>
{
    // Two open batches with different sizes and cutoffs, of which each has room for occurrences that
    // the other holds. The IDs are in the reverse order of the times, by which a batch takes the
    // oldest.
    [Fact]
    public async Task DueIntentRetention_BesideAnotherCleanerOfTheScope_DeletesTheOldestThatAreFree()
    {
        await using var harness = await HarnessAsync();
        var cutoff = await CloseAsync(harness, 5);

        await using var first = await BeginAsync(harness);
        await using var second = await BeginAsync(harness);
        Assert.Equal(2, await DeleteAsync(harness, first, cutoff, 2));
        // The second batch has room for occurrence 1, which closed exactly at its cutoff.
        Assert.Equal(2, await DeleteAsync(harness, second, cutoff.AddMinutes(-1), 3));
        Assert.Equal(1, await DeleteAsync(harness, first, cutoff, 10));
        await first.RollbackAsync();
        await second.CommitAsync();

        Assert.Equal([Id(1), Id(4), Id(5)], await StoredAsync(harness));
    }

    // A deletion waits for every lock on a row, also for the weakest, which a foreign key to the
    // table takes. So the read asks for the strongest, and passes an occurrence that it can't have.
    [Fact]
    public async Task DueIntentRetention_BesideAReaderThatHoldsAnOccurrence_PassesItWithoutWaiting()
    {
        await using var harness = await HarnessAsync();
        var cutoff = await CloseAsync(harness, 3);

        await using var reader = await BeginAsync(harness);
        await ExecuteAsync(
            reader,
            $"SELECT FROM {harness.DueIntentTable} WHERE message_id = '{Id(3)}' FOR KEY SHARE"
        );
        await using var retention = await BeginAsync(harness);
        Assert.Equal(2, await DeleteAsync(harness, retention, cutoff, 2));
        await retention.CommitAsync();

        Assert.Equal([Id(3)], await StoredAsync(harness));
    }

    // The batch has room for the due occurrence, and must leave it to a releaser, which would pass
    // it without a word if retention held it.
    [Fact]
    public async Task Release_BesideAnOpenRetentionBatch_StillGetsTheDueOccurrence()
    {
        await using var harness = await HarnessAsync();
        var cutoff = await CloseAsync(harness, 2);
        var due = await StageAsync(harness, Occurrence(), Due);

        await using var retention = await BeginAsync(harness);
        Assert.Equal(2, await DeleteAsync(harness, retention, cutoff, 10));
        Assert.Equal([due.MessageId], await ReleaseAsync(harness, Due));
        await retention.CommitAsync();

        Assert.Equal([due.MessageId], await StoredAsync(harness));
    }

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);

    // Stages and releases occurrences with messages numbered from 1, each closed a minute before the
    // one with the number below it, and returns a cutoff after all of them.
    private static async Task<DateTimeOffset> CloseAsync(
        SchedulingHarness<BillingStore> harness,
        int count
    )
    {
        var cutoff = await harness.Storage.DatabaseNowAsync();
        for (int number = 1; number <= count; number++)
        {
            var message = new OutgoingMessage(Id(number), "route", "name", 1, Json("{}"));
            await harness.CommitAsync(transaction =>
                harness.DueIntents().StageAsync(transaction, Occurrence(), Due, message, Token)
            );
            Assert.Single(await ReleaseAsync(harness, Due));
            await harness.Storage.SetAsync(
                harness.DueIntentTable,
                message.MessageId,
                "closed_at = @at",
                cutoff.AddMinutes(-number)
            );
        }

        return cutoff;
    }

    private static async Task<StorageTransaction> BeginAsync(
        SchedulingHarness<BillingStore> harness
    )
    {
        var transaction = await harness.Storage.BeginAsync();
        await ExecuteAsync(transaction, "SET LOCAL lock_timeout = '5s'");
        return transaction;
    }

    private static async Task ExecuteAsync(StorageTransaction session, string sql)
    {
        await using var command = session.Transaction.Connection!.CreateCommand();
        command.Transaction = session.Transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private static Task<int> DeleteAsync(
        SchedulingHarness<BillingStore> harness,
        StorageTransaction retention,
        DateTimeOffset closedBefore,
        int batchSize
    ) => harness.DeleteClosedAsync(retention.Transaction, Scope, closedBefore, batchSize);

    private static Task<IReadOnlyList<Guid>> StoredAsync(SchedulingHarness<BillingStore> harness) =>
        harness.Storage.MessageIdsInOrderAsync(harness.DueIntentTable);

    // PostgreSQL orders these IDs as their numbers.
    private static Guid Id(int number) => new(number, 0, 0, new byte[8]);
}
