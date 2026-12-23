namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

// The stored values of one generation. Definition is compared as exact text; Progress is the
// planner's versioned cursor.
internal sealed record RecurringIntentRecord(
    string Definition,
    string Progress,
    RecurringIntentState State
)
{
    internal static RecurringIntentRecord From(RecurrenceDefinition definition) =>
        new(
            definition.Descriptor,
            RecurrencePlanner.Start(definition).Write(),
            RecurringIntentState.Active
        );
}
