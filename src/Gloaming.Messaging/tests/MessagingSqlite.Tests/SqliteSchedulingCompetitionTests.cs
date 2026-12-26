using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// Caller transactions begin deferred, the hardest case: each operation must take the write lock
// itself.
public sealed class SqliteSchedulingCompetitionTests : SchedulingCompetitionBehaviour<BillingStore>
{
    // None of these writes a row, so only the lock taken before the read can hold the other writer
    // back. Without it that writer commits, and what the operation answered is already out of date.
    [Fact]
    public async Task SchedulingDecision_ThatWritesNothingInADeferredTransaction_BlocksAnotherWriter()
    {
        await using var harness = await HarnessAsync();
        var set = Set();
        await RegisterAsync(harness, set, Definition());
        await AddAsync(harness, set, "ana");
        var competitor = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        competitor.DefaultTimeout = 1;
        foreach (
            var decision in new Func<DbTransaction, Task>[]
            {
                async tx =>
                    Assert.Equal(
                        DueIntentSuppression.Missing,
                        await harness.DueIntents().SuppressAsync(tx, Occurrence(), Token)
                    ),
                async tx =>
                    Assert.Equal(
                        new(0, false),
                        await harness
                            .DueIntents()
                            .SuppressPendingAsync(tx, Scope, Guid.NewGuid(), 10, Token)
                    ),
                async tx =>
                    Assert.Empty(
                        await harness
                            .DueIntents()
                            .ReleaseAsync(tx, Scope, Due.AddMinutes(-1), 10, Token)
                    ),
                async tx =>
                    Assert.Equal(
                        ContributionResult.Duplicate,
                        await harness.ContributionSets().AddAsync(tx, set, "ana", Value(), Token)
                    ),
                async tx =>
                    Assert.Equal(
                        ContributionTimeoutResult.NotDue,
                        await harness
                            .ContributionSets()
                            .TimeoutAsync(tx, set, Due.AddMinutes(-1), Token)
                    ),
            }
        )
            await harness.CommitAsync(async transaction =>
            {
                await decision(transaction);
                await using var write = competitor.CreateCommand();
                write.CommandText = "INSERT INTO \"invoices\" (id) VALUES ('competitor')";
                var busy = Assert.Throws<SqliteException>(() => write.ExecuteNonQuery());
                Assert.Equal(5, busy.SqliteErrorCode);
            });
    }

    // What two releases do on a server without waiting. A release that skipped the held occurrences
    // would answer while the first is open; this one waits until its busy timeout ends the wait.
    [Fact]
    public async Task Release_BesideAnOpenRelease_FailsBusyAndTakesWhatIsLeftAfterTheCommit()
    {
        await using var harness = await HarnessAsync();
        List<Guid> staged = [];
        for (int index = 0; index < 3; index++)
            staged.Add((await StageAsync(harness, Occurrence(), Due.AddMinutes(index))).MessageId);

        var competitor = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        competitor.DefaultTimeout = 1;
        await using (var first = await harness.Storage.BeginAsync())
        {
            Assert.Equal(
                staged[..2],
                await harness
                    .DueIntents()
                    .ReleaseAsync(first.Transaction, Scope, Due.AddDays(1), 2, Token)
            );
            await using (var second = competitor.BeginTransaction(deferred: true))
            {
                var busy = await Assert.ThrowsAsync<SqliteException>(() =>
                    harness.DueIntents().ReleaseAsync(second, Scope, Due.AddDays(1), 2, Token)
                );
                Assert.Equal(5, busy.SqliteErrorCode);
            }

            await first.CommitAsync();
        }

        Assert.Equal(staged[2..], await ReleaseAsync(harness, Due.AddDays(1)));
        Assert.Equal(3L, await OutboxAsync(harness));
    }

    protected override Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        SqliteScheduling.CreateAsync<BillingStore>();
}
