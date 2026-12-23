namespace Gloaming.Messaging;

/// <summary>The instants at which recurring work is due, computed forward from an anchor.</summary>
/// <remarks>
/// <see cref="IntervalRecurrenceCalendar"/> is one; the <c>Gloaming.Messaging.Recurrence</c> package
/// has a cron calendar. A generation retains <see cref="Descriptor"/> when it is registered and is
/// planned only with a calendar whose descriptor is the same.
/// </remarks>
public interface IRecurrenceCalendar
{
    /// <summary>Everything the instants depend on, as text that is compared exactly.</summary>
    /// <remarks>It names the kind of calendar and changes whenever <see cref="NextAfter"/> could return
    /// other instants, for example after an update of the time-zone rules it reads.</remarks>
    string Descriptor { get; }

    /// <summary>Finds the first occurrence that is after both an instant and the calendar's
    /// anchor.</summary>
    /// <remarks>Depends on nothing but the argument and what <see cref="Descriptor"/> names.
    /// </remarks>
    /// <param name="after">The instant the occurrence must follow.</param>
    /// <returns>The occurrence, in UTC at whole microseconds, or null when none is left.</returns>
    DateTimeOffset? NextAfter(DateTimeOffset after);
}
