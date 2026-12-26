namespace Gloaming.Messaging;

// The numbers are part of the stored definition.
internal enum MissedOccurrencePolicy
{
    Skip = 1,
    Coalesce = 2,
    CatchUp = 3,
}
