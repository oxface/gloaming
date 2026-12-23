using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>Occurrences at a fixed elapsed interval after an anchor.</summary>
/// <remarks>A <see cref="TimeSpan"/> cannot express calendar months, whose lengths differ, or a local
/// time across a daylight-saving change. Use a cron calendar with a time zone for those.</remarks>
public sealed class IntervalRecurrenceCalendar : IRecurrenceCalendar
{
    private readonly DateTimeOffset _anchor;
    private readonly TimeSpan _interval;

    /// <summary>Checks the calendar and describes it.</summary>
    /// <param name="version">The consumer's version of the schedule; a change needs a new
    /// generation.</param>
    /// <param name="anchor">The instant the intervals count from, in UTC at whole microseconds. It is
    /// not an occurrence itself.</param>
    /// <param name="interval">The time between occurrences: positive and whole
    /// microseconds.</param>
    /// <exception cref="ArgumentException"><paramref name="version"/> is blank, or
    /// <paramref name="anchor"/> or <paramref name="interval"/> is not as described.</exception>
    public IntervalRecurrenceCalendar(string version, DateTimeOffset anchor, TimeSpan interval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        MessagingStorageRules.AdmitInstant(anchor, nameof(anchor));
        if (interval <= TimeSpan.Zero || interval.Ticks % TimeSpan.TicksPerMicrosecond != 0)
            throw new ArgumentException(
                "Use a positive interval of whole microseconds.",
                nameof(interval)
            );

        _anchor = anchor;
        _interval = interval;
        // Tick arithmetic depends on no library or runtime version, so none is named.
        Descriptor = JsonSerializer.Serialize(
            new
            {
                Kind = "interval",
                Version = version,
                Anchor = anchor,
                IntervalTicks = interval.Ticks,
            }
        );
    }

    /// <inheritdoc />
    public string Descriptor { get; }

    /// <inheritdoc />
    public DateTimeOffset? NextAfter(DateTimeOffset after)
    {
        long elapsed = Math.Max(0, after.UtcTicks - _anchor.Ticks);
        long steps = elapsed / _interval.Ticks + 1;
        if (steps > (DateTimeOffset.MaxValue.Ticks - _anchor.Ticks) / _interval.Ticks)
            return null;

        return new DateTimeOffset(_anchor.Ticks + steps * _interval.Ticks, TimeSpan.Zero);
    }
}
