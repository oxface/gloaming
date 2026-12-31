using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Which occurrences a batch of due-intent retention locks, beside other sessions that hold some or
// want some.
public sealed class DueIntentRetentionLockingTests(SqlServerFixture sqlServer)
    : DueIntentSuite<BillingStore>
{
    // Two open batches with different sizes and cutoffs, of which each has room for occurrences that
    // the other holds. The IDs are in the reverse order of the times, by which a batch takes the
    // oldest.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DueIntentRetention_BesideAnotherCleanerOfTheScope_DeletesTheOldestThatAreFree(
        bool readCommittedSnapshot
    )
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot);
        await CloseAsync(harness, 5);

        await using var first = await harness.BeginBoundedAsync();
        await using var second = await harness.BeginBoundedAsync();
        Assert.Equal(2, await DeleteAsync(harness, first, beforeDay: 6, 2));
        // The second batch has room for the occurrence that closed exactly at its cutoff.
        Assert.Equal(2, await DeleteAsync(harness, second, beforeDay: 5, 3));
        Assert.Equal(1, await DeleteAsync(harness, first, beforeDay: 6, 10));
        await first.RollbackAsync();
        await second.CommitAsync();

        Assert.Equal([Id(10), Id(40), Id(50)], await StoredAsync(harness));
    }

    // A deletion locks three things, and another transaction can hold any of them. A shared lock is
    // the weakest that a deletion waits for, and an update lock would be granted beside it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DueIntentRetention_OccurrencesThatAReaderHoldsByEachIndex_ArePassedWithoutWaiting(
        bool readCommittedSnapshot
    )
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot);
        await CloseAsync(harness, 4);

        await using var reader = await harness.Storage.BeginAsync();
        await HoldAsync("ix_closed", $"scope_key = N'{Scope}' AND closed_at = '2001-01-01'");
        await HoldAsync(
            "[pk_due)intents]",
            $"scope_key = N'{Scope}' AND schedule_id = '{Id(1)}' AND occurrence_id = '{Id(40)}'"
        );
        await HoldAsync("ix_message", $"message_id = '{Id(30)}'");
        await using var retention = await harness.BeginBoundedAsync();
        Assert.Equal(1, await DeleteAsync(harness, retention, beforeDay: 6, 1));
        Assert.Equal(0, await DeleteAsync(harness, retention, beforeDay: 6, 10));
        await retention.CommitAsync();

        Assert.Equal([Id(30), Id(40), Id(50)], await StoredAsync(harness));

        // Selects only what every index has, so that it reads no other.
        Task HoldAsync(string index, string occurrence) =>
            harness.ExecuteAsync(
                $"""
                DECLARE @id uniqueidentifier;
                SELECT @id = occurrence_id FROM {harness.DueIntentTable} WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK, INDEX({index}))
                WHERE {occurrence}
                """,
                reader
            );
    }

    // The batch has room for the due occurrence, and must leave it to a releaser, which would pass
    // it without a word if retention held it.
    [Fact]
    public async Task Release_BesideAnOpenRetentionBatch_StillGetsTheDueOccurrence()
    {
        await using var harness = await HarnessAsync(readCommittedSnapshot: true);
        await CloseAsync(harness, 2);
        var due = await StageAsync(harness, Occurrence(), Due);

        await using var retention = await harness.BeginBoundedAsync();
        Assert.Equal(2, await DeleteAsync(harness, retention, beforeDay: 6, 10));
        await using var release = await harness.BeginBoundedAsync();
        Assert.Equal(
            [due.MessageId],
            await harness.DueIntents().ReleaseAsync(release.Transaction, Scope, Due, 10, Token)
        );
        await release.CommitAsync();
        await retention.CommitAsync();

        Assert.Equal([due.MessageId], await StoredAsync(harness));
    }

    // Closed occurrences of one schedule: number n closed on day n of 2001, and its IDs count down
    // from 50 in tens.
    private static async Task CloseAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        int count
    )
    {
        for (int day = 1; day <= count; day++)
            await harness.ExecuteAsync(
                $"""
                INSERT INTO {harness.DueIntentTable} (scope_key, schedule_id, occurrence_id, due_at, state, closed_at, message_id, route_key, message_name, schema_version, payload)
                VALUES (N'{Scope}', '{Id(1)}', '{Id(60 - 10 * day)}', '2001-01-01', 3, '2001-01-0{day}', '{Id(
                    60 - 10 * day
                )}', N'route', N'name', 1, N'7')
                """
            );
    }

    private static Task<int> DeleteAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        StorageTransaction retention,
        int beforeDay,
        int batchSize
    ) =>
        harness.DeleteClosedAsync(
            retention.Transaction,
            Scope,
            new(2001, 1, beforeDay, 0, 0, 0, TimeSpan.Zero),
            batchSize
        );

    private static Task<IReadOnlyList<Guid>> StoredAsync(
        SqlServerScheduling.Harness<BillingStore> harness
    ) => harness.Storage.MessageIdsInOrderAsync(harness.DueIntentTable);

    // SQL Server orders these IDs as their numbers.
    private static Guid Id(int number) => new($"00000000-0000-0000-0000-{number:d12}");

    private Task<SqlServerScheduling.Harness<BillingStore>> HarnessAsync(
        bool readCommittedSnapshot
    ) => SqlServerScheduling.CreateAsync<BillingStore>(sqlServer, readCommittedSnapshot);
}
