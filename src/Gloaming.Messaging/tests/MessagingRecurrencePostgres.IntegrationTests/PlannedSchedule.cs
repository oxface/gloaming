namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

// What a generation is registered and planned with.
public sealed record PlannedSchedule(IRecurrenceCalendar Calendar, MissedOccurrences Missed);
