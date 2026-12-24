namespace Gloaming.Messaging.StorageBehaviour;

// The arguments a package's due-intent retention refuses before it uses the caller's transaction.
public static class ClosedIntentRetention
{
    public static async Task RefusesInvalidArgumentsAsync(Func<string, int, Task<int>> deleteClosed)
    {
        await Assert.ThrowsAsync<ArgumentException>("scopeKey", () => deleteClosed("billing ", 1));
        foreach (int size in new[] { 0, MessagingStorageRules.MaximumRetentionBatchSize + 1 })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>("batchSize", () =>
                deleteClosed("billing", size)
            );
    }
}
