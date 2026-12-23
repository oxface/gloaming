using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cronos;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

/// <summary>The explicitly selected treatment of unplanned occurrences at or before a planning cutoff.</summary>
public sealed class MissedOccurrences
{
    private MissedOccurrences(MissedOccurrencePolicy policy, int? maximum) =>
        (Policy, Maximum) = (policy, maximum);

    /// <summary>Omit unplanned elapsed occurrences. Already staged finite work is retained.</summary>
    public static MissedOccurrences Skip { get; } = new(MissedOccurrencePolicy.Skip, null);

    /// <summary>Emit only the latest unplanned occurrence through a captured cutoff, after bounded forward scanning completes.</summary>
    public static MissedOccurrences Coalesce { get; } = new(MissedOccurrencePolicy.Coalesce, null);

    /// <summary>Emit earliest unplanned elapsed occurrences in batches of at most <paramref name="maximum"/>, including any newly armed future occurrence.</summary>
    /// <param name="maximum">The most occurrences one planning call stages, at least 1.</param>
    /// <returns>The policy.</returns>
    public static MissedOccurrences CatchUp(int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);

        return new(MissedOccurrencePolicy.CatchUp, maximum);
    }

    internal MissedOccurrencePolicy Policy { get; }

    // The most occurrences one planning call stages, where the policy sets one.
    internal int? Maximum { get; }

    internal bool Admits(int staged) => Maximum is not { } maximum || staged < maximum;
}

/// <summary>Explicit supported cron syntax. The numeric assignments are protocol values.</summary>
public enum RecurrenceCronFormat
{
    /// <summary>Minute, hour, day, month, day of week.</summary>
    FiveFields = 1,

    /// <summary>Second, minute, hour, day, month, day of week.</summary>
    SixFields = 2,
}

/// <summary>An immutable calendar definition. Changing its version, inputs, zone rules or, for cron, the Cronos version requires a new retained generation.</summary>
public sealed class RecurrenceDefinition
{
    private readonly CronExpression? cron;
    private readonly TimeZoneInfo? zone;
    private readonly long intervalTicks;
    internal DateTimeOffset Anchor { get; }
    internal MissedOccurrences Missed { get; }
    internal string Descriptor { get; }

    private RecurrenceDefinition(
        string version,
        DateTimeOffset anchor,
        MissedOccurrences missed,
        TimeSpan? interval,
        string? expression,
        RecurrenceCronFormat? format,
        TimeZoneInfo? zone,
        string? rulesVersion
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(missed);
        RequireInstant(anchor);

        Anchor = anchor;
        Missed = missed;
        this.zone = zone;
        intervalTicks = interval?.Ticks ?? 0;
        if (expression is not null)
            cron = CronExpression.Parse(
                expression,
                format == RecurrenceCronFormat.FiveFields
                    ? CronFormat.Standard
                    : CronFormat.IncludeSeconds
            );

        Descriptor = JsonSerializer.Serialize(
            new
            {
                Protocol = 1,
                Version = version,
                Anchor = anchor,
                IntervalTicks = intervalTicks,
                Expression = expression,
                Format = format,
                Zone = zone?.Id,
                RulesVersion = rulesVersion,
                // A conservative mismatch detector for the rules of the zone object used below;
                // not a portable zone snapshot or an attestation of the host's tzdata source.
                ZoneFingerprint = zone is null ? null : Hash(ZoneRules(zone)),
                // An interval is tick arithmetic, so neither the runtime nor Cronos can move its
                // occurrences. No definition retains the runtime version: for cron the zone hash
                // covers the rules of the zone the runtime loaded, without stopping at every patch.
                Evaluator = cron is null
                    ? null
                    : typeof(CronExpression)
                        .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                        ?.InformationalVersion,
                MissedPolicy = missed.Policy,
                CatchUpMaximum = missed.Maximum,
            }
        );
    }

    /// <summary>Uses elapsed UTC intervals strictly after the caller's anchor; no local calendar is inferred.</summary>
    /// <remarks>A fixed <see cref="TimeSpan"/> cannot express calendar months, whose lengths differ, or local wall-clock times across a daylight-saving change. Use <see cref="Cron"/> with an explicit zone for those, for example <c>0 9 1 * *</c> with <see cref="RecurrenceCronFormat.FiveFields"/> for 09:00 on the first of each month.</remarks>
    public static RecurrenceDefinition Every(
        string version,
        DateTimeOffset anchor,
        TimeSpan interval,
        MissedOccurrences missed
    )
    {
        if (interval <= TimeSpan.Zero || interval.Ticks % 10 != 0)
            throw new ArgumentException(
                "Use a positive interval at microsecond precision.",
                nameof(interval)
            );

        return new(version, anchor, missed, interval, null, null, null, null);
    }

    /// <summary>Uses forward Cronos evaluation with an explicit zone, caller-attested rules version, syntax and anchor.</summary>
    /// <remarks>The consumer pins and verifies its actual time-zone data source. The zone fingerprint covers the zone ID, base offset and adjustment rules, not the localized names; it is a conservative mismatch check, not portable rule restoration.</remarks>
    public static RecurrenceDefinition Cron(
        string version,
        DateTimeOffset anchor,
        string expression,
        RecurrenceCronFormat format,
        TimeZoneInfo zone,
        string rulesVersion,
        MissedOccurrences missed
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        ArgumentException.ThrowIfNullOrWhiteSpace(rulesVersion);
        ArgumentNullException.ThrowIfNull(zone);
        if (!Enum.IsDefined(format))
            throw new ArgumentOutOfRangeException(nameof(format));

        return new(version, anchor, missed, null, expression, format, zone, rulesVersion);
    }

    internal DateTimeOffset? Next(DateTimeOffset after)
    {
        if (cron is not null)
            return cron.GetNextOccurrence(after, zone!, inclusive: false)?.ToUniversalTime();

        long elapsed = after.Ticks - Anchor.Ticks;
        long steps = elapsed / intervalTicks + 1;
        if (steps > (DateTimeOffset.MaxValue.Ticks - Anchor.Ticks) / intervalTicks)
            return null;

        return new DateTimeOffset(Anchor.Ticks + steps * intervalTicks, TimeSpan.Zero);
    }

    internal static void RequireInstant(DateTimeOffset instant)
    {
        if (instant.Offset != TimeSpan.Zero || instant.Ticks % 10 != 0)
            throw new ArgumentException("Use an explicit UTC instant at microsecond precision.");
    }

    // Only what places an occurrence. The display, standard and daylight names are left out:
    // runtimes localize them from the UI culture and ICU data at first use. JSON numbers are
    // culture-invariant. A rule's internal flag that fixes its offset for the whole period (Unix
    // zones set it) has no public accessor and is left out; the host's zone source sets it, and a
    // change of source is attested as a rules change (README).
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

    internal static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
