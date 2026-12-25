using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// A recurrence harness plus the contribution tables in the same database, and the due-intent and
// contribution stores.
public abstract class SchedulingHarness<TStore>(StorageHarness<TStore> storage)
    : RecurrenceHarness<TStore>(storage)
{
    // The quoted names the suite reads stored state from.
    public abstract string SetTable { get; }
    public abstract string ContributionTable { get; }

    public abstract IDueIntents<TStore> DueIntents(
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    );

    public abstract Task<int> DeleteClosedAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset closedBefore,
        int batchSize
    );

    public abstract IContributionSets<TStore> ContributionSets(
        IOutbox<TStore> outbox,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes,
        int maximumExpected = 100
    );

    // Waits until the competitor waits for another operation's open transaction, where the database
    // shows it.
    public abstract Task WaitUntilBlockedAsync(Task competitor);

    public IContributionSets<TStore> ContributionSets() => ContributionSets(Storage.Outbox);
}
