namespace Gloaming.Messaging.Recurrence;

/// <summary>The fields of a cron expression. The numbers are part of a retained
/// definition.</summary>
public enum RecurrenceCronFormat
{
    /// <summary>Minute, hour, day, month, day of week.</summary>
    FiveFields = 1,

    /// <summary>Second, minute, hour, day, month, day of week.</summary>
    SixFields = 2,
}
