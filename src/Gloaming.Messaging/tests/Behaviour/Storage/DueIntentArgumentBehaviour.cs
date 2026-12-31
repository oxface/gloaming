using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// ArgumentBehaviour for due intents: what they refuse before they use the caller's transaction.
// Nobody opens the harness, and the transaction throws when a store uses it.
public abstract class DueIntentArgumentBehaviour<TStore>(
    DueIntentHarness<TStore> unopened,
    DbTransaction untouchable
)
{
    private const string Scope = "billing";

    [Fact]
    public async Task ClosedIntentRetention_WithAnInvalidScopeOrBatchSize_IsRejectedBeforeUsingTheTransaction()
    {
        await Assert.ThrowsAsync<ArgumentException>("scopeKey", () => DeleteAsync(Scope + " ", 1));
        foreach (int size in new[] { 0, MessagingStorageRules.MaxRetentionBatchSize + 1 })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>("batchSize", () =>
                DeleteAsync(Scope, size)
            );

        Task<int> DeleteAsync(string scope, int batchSize) =>
            unopened.DeleteClosedAsync(untouchable, scope, DateTimeOffset.UnixEpoch, batchSize);
    }
}
