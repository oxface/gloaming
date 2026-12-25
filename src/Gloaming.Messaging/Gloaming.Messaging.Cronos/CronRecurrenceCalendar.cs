using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cronos;

namespace Gloaming.Messaging.Cronos;

/// <summary>Occurrences of a cron expression in one time zone, evaluated by Cronos.</summary>
/// <remarks>
/// <see cref="Descriptor"/> holds the constructor's arguments, a hash of the zone's rules (its ID,
/// base offset and adjustment rules, without the localized names) and the Cronos version, so a
/// generation is not planned after one of them changed. The hash detects a mismatch; it cannot
/// restore the rules.
/// </remarks>
public sealed class CronRecurrenceCalendar : IRecurrenceCalendar
{
    private readonly DateTimeOffset _anchor;
    private readonly CronExpression _cron;
    private readonly TimeZoneInfo _zone;

    /// <summary>Parses the expression and describes the calendar.</summary>
    /// <param name="version">The consumer's version of the schedule; a change needs a new
    /// generation.</param>
    /// <param name="anchor">The instant occurrences must follow, in UTC at whole
    /// microseconds.</param>
    /// <param name="expression">The cron expression.</param>
    /// <param name="format">Which fields the expression has.</param>
    /// <param name="zone">The zone the expression's local times are in.</param>
    /// <param name="rulesVersion">The consumer's name for the time-zone data its host loads, such as
    /// a tzdata release.</param>
    /// <exception cref="ArgumentException"><paramref name="version"/>,
    /// <paramref name="expression"/> or <paramref name="rulesVersion"/> is blank, or
    /// <paramref name="anchor"/> is not as described.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a defined
    /// value.</exception>
    /// <exception cref="CronFormatException">The expression does not parse.</exception>
    public CronRecurrenceCalendar(
        string version,
        DateTimeOffset anchor,
        string expression,
        RecurrenceCronFormat format,
        TimeZoneInfo zone,
        string rulesVersion
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesVersion);
        ArgumentNullException.ThrowIfNull(zone);
        if (!Enum.IsDefined(format))
            throw new ArgumentOutOfRangeException(nameof(format));

        if (anchor.Offset != TimeSpan.Zero || anchor.Ticks % TimeSpan.TicksPerMicrosecond != 0)
            throw new ArgumentException(
                "The anchor must be UTC at whole microseconds.",
                nameof(anchor)
            );

        _anchor = anchor;
        _zone = zone;
        _cron = CronExpression.Parse(
            expression,
            format == RecurrenceCronFormat.FiveFields
                ? CronFormat.Standard
                : CronFormat.IncludeSeconds
        );
        // The .NET runtime version is left out: the hash covers the rules the runtime loaded, so a
        // servicing patch matters only when it changes them.
        Descriptor = JsonSerializer.Serialize(
            new
            {
                Kind = "cron",
                Version = version,
                Anchor = _anchor,
                Expression = expression,
                Format = format,
                Zone = zone.Id,
                RulesVersion = rulesVersion,
                ZoneFingerprint = Hash(ZoneRules(zone)),
                Evaluator = typeof(CronExpression)
                    .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion,
            }
        );
    }

    /// <inheritdoc />
    public string Descriptor { get; }

    /// <inheritdoc />
    /// <remarks>A daily time that a spring change skips is due at the first instant after the gap,
    /// and one that an autumn change repeats is due once. An interval expression, such as
    /// <c>*/30 * * * *</c>, is due in both repeated hours.</remarks>
    public DateTimeOffset? NextAfter(DateTimeOffset after) =>
        _cron
            .GetNextOccurrence(after < _anchor ? _anchor : after, _zone, inclusive: false)
            ?.ToUniversalTime();

    // Only what places an occurrence. The display, standard and daylight names are left out:
    // runtimes localize them from the UI culture and ICU data at first use. JSON numbers are
    // culture-invariant. A rule's internal flag that fixes its offset for the whole period (Unix
    // zones set it) has no public accessor and is left out; the host's zone source sets it, and a
    // change of source is attested as a rules change (recurrence guide).
    private static string ZoneRules(TimeZoneInfo zone) =>
        JsonSerializer.Serialize(
            new
            {
                zone.Id,
                BaseUtcOffset = zone.BaseUtcOffset.Ticks,
                Rules = zone.GetAdjustmentRules()
                    .Select(rule =>
                        (long[])
                            [
                                rule.DateStart.Ticks,
                                rule.DateEnd.Ticks,
                                rule.DaylightDelta.Ticks,
                                rule.BaseUtcOffsetDelta.Ticks,
                                .. Transition(rule.DaylightTransitionStart),
                                .. Transition(rule.DaylightTransitionEnd),
                            ]
                    ),
            }
        );

    private static long[] Transition(TimeZoneInfo.TransitionTime time) =>
        [
            time.TimeOfDay.Ticks,
            time.IsFixedDateRule ? 1 : 0,
            time.Month,
            time.Week,
            time.Day,
            (long)time.DayOfWeek,
        ];

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
