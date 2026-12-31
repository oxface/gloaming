using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// A recurrence harness plus the contribution tables in the same database, and the contribution
// stores.
public abstract class SchedulingHarness<TStore>(StorageHarness<TStore> storage)
    : RecurrenceHarness<TStore>(storage)
{
    // The quoted names the suite reads stored state from.
    public abstract string SetTable { get; }
    public abstract string ContributionTable { get; }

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

    public IContributionSets<TStore> ContributionSets() => ContributionSets(Storage.Outbox);
}
