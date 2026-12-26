namespace Gloaming.Messaging.Cronos;

/// <summary>The fields of a cron expression.</summary>
/// <remarks>The numbers are part of a stored definition.</remarks>
public enum RecurrenceCronFormat
{
    /// <summary>Minute, hour, day, month, day of week.</summary>
    FiveFields = 1,

    /// <summary>Second, minute, hour, day, month, day of week.</summary>
    SixFields = 2,
}
