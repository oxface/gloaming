using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.Sqlite.Tests;

// The shared claim cases through plain Microsoft.Data.Sqlite, and several dispatchers at once.
public sealed class SqliteOutboxClaimTests : OutboxClaimBehaviour<BillingStore>
{
    // OutboxCompetitionBehaviour's proof for the servers. The dispatchers hold no transaction while
    // they publish, so it holds here too, where the driver polls for the write lock.
    [Fact]
    public async Task Dispatchers_ConcurrentOnOneBacklog_ShareItAndPublishEachMessageOnce()
    {
        await using var harness = await HarnessAsync();

        await DispatchConcurrentlyAsync(harness);
    }

    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}
