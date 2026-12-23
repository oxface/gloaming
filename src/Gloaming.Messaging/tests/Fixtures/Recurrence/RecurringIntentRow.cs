using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

namespace Gloaming.Messaging.RecurrenceProof;

// A read-only view of the stored generations, so proofs can assert them with LINQ.
public sealed class RecurringIntentRow
{
    public string ScopeKey { get; private set; } = null!;
    public Guid ScheduleId { get; private set; }
    public Guid GenerationId { get; private set; }
    public string Definition { get; private set; } = null!;
    public string Progress { get; private set; } = null!;
    public RecurringIntentState State { get; private set; }
}
