namespace Gloaming.Messaging.StorageBehaviour;

// A due-intent harness plus the generation table in the same database, and recurrence bound to
// both.
public abstract class RecurrenceHarness<TStore>(StorageHarness<TStore> storage)
    : DueIntentHarness<TStore>(storage)
{
    // The quoted name the suite reads stored state from.
    public abstract string GenerationTable { get; }

    // The name of the table's check that the definition and the progress are JSON.
    public virtual string JsonCheck => "ck_recurrence_json";

    public abstract IRecurringIntents<TStore> Recurrence { get; }
}
