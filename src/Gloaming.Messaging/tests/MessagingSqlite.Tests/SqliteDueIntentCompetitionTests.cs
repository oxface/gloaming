using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// Caller transactions begin deferred, the hardest case: each operation must take the write lock
// itself.
public sealed class SqliteDueIntentCompetitionTests : DueIntentCompetitionBehaviour<BillingStore>
{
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

    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await SqliteScheduling.CreateAsync<BillingStore>();
}
