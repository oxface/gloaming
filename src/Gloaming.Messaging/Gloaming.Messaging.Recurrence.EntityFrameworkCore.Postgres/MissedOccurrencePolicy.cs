namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

// The numbers are part of the retained definition.
internal enum MissedOccurrencePolicy
{
    Skip = 1,
    Coalesce = 2,
    CatchUp = 3,
}
