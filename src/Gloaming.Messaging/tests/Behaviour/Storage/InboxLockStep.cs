using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.StorageBehaviour;

// Calls the lock step of a database package's processor by reflection. The step is protected, and a
// processing step asks it for one delivery, so no public call reaches it with another count.
public static class InboxLockStep
{
    public static async Task<IReadOnlyList<Guid>> LockAsync<TStore>(
        IInboxProcessor<TStore> processor,
        DbTransaction transaction,
        string subscription,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        var step = typeof(InboxProcessor<TStore>).GetMethod(
            "LockAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var locked = await (Task<IReadOnlyList<RetainedIncoming>>)
            step.Invoke(
                processor,
                BindingFlags.DoNotWrapExceptions,
                binder: null,
                [transaction, subscription, batchSize, cancellationToken],
                culture: null
            )!;
        return [.. locked.Select(delivery => delivery.MessageId)];
    }
}
