using System.Data.Common;
using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;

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
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    );

    public abstract Task<int> DeleteClosedAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset closedBefore,
        int batchSize,
        CancellationToken? token = null
    );

    public abstract IContributionSets<TStore> ContributionSets(
        IOutbox<TStore> outbox,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes,
        int maxExpected = 100
    );

    // The registration of a contribution-set store over any two tables, and their DDL text.
    public abstract void RegisterContributionSets(
        IServiceCollection services,
        StorageTable sets,
        StorageTable contributions,
        int maxExpected = 100
    );

    public abstract string CreateContributionTablesSql(
        StorageTable sets,
        StorageTable contributions
    );

    // Waits until the competitor waits for another operation's open transaction, where the database
    // shows it.
    public abstract Task WaitUntilBlockedAsync(Task competitor);

    public IContributionSets<TStore> ContributionSets() => ContributionSets(Storage.Outbox);
}
