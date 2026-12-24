namespace Gloaming.Messaging.Postgres.Tests;

// What a generation is registered and planned with.
public sealed record PlannedSchedule(IRecurrenceCalendar Calendar, MissedOccurrences Missed);
