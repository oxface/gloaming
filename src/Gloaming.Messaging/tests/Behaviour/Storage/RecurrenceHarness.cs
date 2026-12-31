namespace Gloaming.Messaging.StorageBehaviour;

// A due-intent harness plus the generation table in the same database, and recurrence bound to
// both.
public abstract class RecurrenceHarness<TStore>(StorageHarness<TStore> storage)
    : DueIntentHarness<TStore>(storage)
{
    // The quoted name the suite reads stored state from.
    public abstract string GenerationTable { get; }

    public abstract IRecurringIntents<TStore> Recurrence { get; }
}
