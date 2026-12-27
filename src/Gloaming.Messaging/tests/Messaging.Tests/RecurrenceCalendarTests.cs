using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Cronos;
using Gloaming.Messaging.Cronos;

namespace Gloaming.Messaging.Tests;

// Which instants a zoned calendar yields, and which calendar inputs its descriptor binds a stored
// generation to.
public sealed class RecurrenceCalendarTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, string, string, string[]> DaylightCases =>
        new()
        {
            {
                "America/New_York",
                "30 2 * * *",
                "2026-03-08T00:00:00Z",
                ["2026-03-08T07:00:00Z", "2026-03-09T06:30:00Z"]
            },
            {
                "America/New_York",
                "30 1 * * *",
                "2026-11-01T00:00:00Z",
                ["2026-11-01T05:30:00Z", "2026-11-02T06:30:00Z"]
            },
            {
                "America/New_York",
                "*/30 * * * *",
                "2026-11-01T04:59:00Z",
                [
                    "2026-11-01T05:00:00Z",
                    "2026-11-01T05:30:00Z",
                    "2026-11-01T06:00:00Z",
                    "2026-11-01T06:30:00Z",
                    "2026-11-01T07:00:00Z",
                ]
            },
            {
                "Europe/Kyiv",
                "30 3 * * *",
                "2026-03-29T00:00:00Z",
                ["2026-03-29T01:00:00Z", "2026-03-30T00:30:00Z"]
            },
            {
                "Europe/Kyiv",
                "30 3 * * *",
                "2026-10-25T00:00:00Z",
                ["2026-10-25T00:30:00Z", "2026-10-26T01:30:00Z"]
            },
            {
                "Europe/Kyiv",
                "*/30 * * * *",
                "2026-10-24T23:59:00Z",
                [
                    "2026-10-25T00:00:00Z",
                    "2026-10-25T00:30:00Z",
                    "2026-10-25T01:00:00Z",
                    "2026-10-25T01:30:00Z",
                    "2026-10-25T02:00:00Z",
                ]
            },
        };

    [Theory]
    [MemberData(nameof(DaylightCases))]
    public void CronOccurrences_AcrossDaylightGapsAndOverlaps_AreDueAtTheExpectedUtcInstants(
        string zone,
        string expression,
        string anchor,
        string[] expected
    )
    {
        var calendar = Cron(expression, TimeZoneInfo.FindSystemTimeZoneById(zone), Instant(anchor));
        List<DateTimeOffset> due = [];
        for (
            var next = calendar.NextAfter(DateTimeOffset.MinValue);
            due.Count < expected.Length;
            next = calendar.NextAfter(due[^1])
        )
            due.Add(Assert.NotNull(next));

        Assert.Equal(expected.Select(Instant), due);
        Assert.All(due, instant => Assert.Equal(TimeSpan.Zero, instant.Offset));
    }

    // The description names the anchor exactly, so an anchor read back from storage at another
    // precision, or built in the host's local zone, would describe another calendar.
    [Theory]
    [InlineData("2026-11-04T00:00:00+02:00")]
    [InlineData("2026-11-04T00:00:00.0000001Z")]
    public void CronCalendar_WithAnAnchorNotUtcAtWholeMicroseconds_IsRejected(string anchor) =>
        Assert.Equal(
            "anchor",
            Assert
                .Throws<ArgumentException>(() =>
                    Cron("0 1 * * *", TimeZoneInfo.Utc, Instant(anchor))
                )
                .ParamName
        );

    // Planning refuses another calendar only when the description differs, so it holds every
    // argument. "@daily" parses in both formats.
    [Theory]
    [InlineData("cron", "version")]
    [InlineData("cron", "anchor")]
    [InlineData("cron", "expression")]
    [InlineData("cron", "format")]
    [InlineData("cron", "zone")]
    [InlineData("cron", "rules version")]
    [InlineData("interval", "version")]
    [InlineData("interval", "anchor")]
    [InlineData("interval", "interval")]
    public void Descriptor_WithOneArgumentChanged_Differs(string calendar, string argument)
    {
        Assert.NotEqual(Described("none"), Described(argument));

        string Described(string changed)
        {
            string version = changed == "version" ? "v2" : "v1";
            var anchor = changed == "anchor" ? Anchor.AddDays(1) : Anchor;
            return calendar == "interval"
                ? new IntervalRecurrenceCalendar(
                    version,
                    anchor,
                    TimeSpan.FromMinutes(changed == "interval" ? 6 : 5)
                ).Descriptor
                : new CronRecurrenceCalendar(
                    version,
                    anchor,
                    changed == "expression" ? "@hourly" : "@daily",
                    changed == "format"
                        ? RecurrenceCronFormat.SixFields
                        : RecurrenceCronFormat.FiveFields,
                    Zone(id: changed == "zone" ? "other-zone" : "pinned-zone"),
                    changed == "rules version" ? "dataset-two" : "dataset-one"
                ).Descriptor;
        }
    }

    // Each differing row changes one input of the zone fingerprint; the names row changes only the
    // localized display names, which move no occurrence.
    [Theory]
    [InlineData("names", true)]
    [InlineData("base offset", false)]
    [InlineData("rule start", false)]
    [InlineData("rule end", false)]
    [InlineData("daylight delta", false)]
    [InlineData("base offset delta", false)]
    [InlineData("transition time", false)]
    [InlineData("transition fixed date", false)]
    [InlineData("transition month", false)]
    [InlineData("transition week", false)]
    [InlineData("transition day of week", false)]
    [InlineData("transition day", false)]
    public void CronDescriptor_WithChangedZoneNamesOrRules_DiffersOnlyForChangedRules(
        string change,
        bool same
    )
    {
        var zone = change switch
        {
            "names" => Zone(name: "зона"),
            "base offset" => Zone(offset: TimeSpan.FromHours(1)),
            "rule start" => Zone(start: new(2025, 1, 1)),
            "rule end" => Zone(end: new(2028, 12, 31)),
            "daylight delta" => Zone(delta: TimeSpan.FromMinutes(30)),
            "base offset delta" => Zone(offsetDelta: TimeSpan.FromMinutes(30)),
            "transition time" => Zone(spring: Spring(hour: 1)),
            // Same month, week, day and weekday as the floating spring rule; only the kind differs.
            "transition fixed date" => Zone(spring: Fixed(2, 3, 1)),
            "transition month" => Zone(spring: Spring(month: 4)),
            "transition week" => Zone(spring: Spring(week: 2)),
            "transition day of week" => Zone(spring: Spring(weekday: DayOfWeek.Saturday)),
            "transition day" => Zone(autumn: Fixed(3, 10, 26)),
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };

        Assert.Equal(
            same,
            Cron("0 1 * * *", Zone(), Anchor).Descriptor
                == Cron("0 1 * * *", zone, Anchor).Descriptor
        );
    }

    // Registration stores this text and planning compares it whole, so any change to it, a property's
    // name included, makes every generation registered before unplannable. The text names no version
    // of a library or of the runtime, because tick arithmetic depends on none.
    [Fact]
    public void IntervalDescriptor_OfAFiveMinuteCalendar_IsThisStoredText() =>
        Assert.Equal(
            """{"Kind":"interval","Version":"v1","Anchor":"2026-11-04T00:00:00+00:00","IntervalTicks":3000000000}""",
            new IntervalRecurrenceCalendar("v1", Anchor, TimeSpan.FromMinutes(5)).Descriptor
        );

    // The same for a cron calendar. Cronos decides the instants, so the text names its version, which is
    // the only part that an update may change. The fingerprint is the hash of the zone's rules.
    [Fact]
    public void CronDescriptor_OfADailyCalendarInACustomZone_IsThisStoredText()
    {
        string evaluator = JsonSerializer.Serialize(
            typeof(CronExpression)
                .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
                .InformationalVersion
        );

        Assert.Equal(
            $$"""{"Kind":"cron","Version":"v1","Anchor":"2026-11-04T00:00:00+00:00","Expression":"0 1 * * *","Format":1,"Zone":"pinned-zone","RulesVersion":"dataset-one","ZoneFingerprint":"4dbb47f57d61b925d86a7357251a917380370ec47216021fe884849163717e1a","Evaluator":{{evaluator}}}""",
            Cron("0 1 * * *", Zone(), Anchor).Descriptor
        );
    }

    private static CronRecurrenceCalendar Cron(
        string expression,
        TimeZoneInfo zone,
        DateTimeOffset anchor
    ) => new("v1", anchor, expression, RecurrenceCronFormat.FiveFields, zone, "dataset-one");

    private static DateTimeOffset Instant(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    // Daylight saving from the first Sunday of March to 25 October, 2026-2027.
    private static TimeZoneInfo Zone(
        string name = "zone",
        TimeSpan offset = default,
        DateTime? start = null,
        DateTime? end = null,
        TimeSpan? delta = null,
        TimeSpan offsetDelta = default,
        TimeZoneInfo.TransitionTime? spring = null,
        TimeZoneInfo.TransitionTime? autumn = null,
        string id = "pinned-zone"
    ) =>
        TimeZoneInfo.CreateCustomTimeZone(
            id,
            offset,
            name,
            name,
            name,
            [
                TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                    start ?? new(2026, 1, 1),
                    end ?? new(2027, 12, 31),
                    delta ?? TimeSpan.FromHours(1),
                    spring ?? Spring(),
                    autumn ?? Fixed(3, 10, 25),
                    offsetDelta
                ),
            ]
        );

    private static TimeZoneInfo.TransitionTime Spring(
        int hour = 2,
        int month = 3,
        int week = 1,
        DayOfWeek weekday = DayOfWeek.Sunday
    ) =>
        TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
            new(1, 1, 1, hour, 0, 0),
            month,
            week,
            weekday
        );

    private static TimeZoneInfo.TransitionTime Fixed(int hour, int month, int day) =>
        TimeZoneInfo.TransitionTime.CreateFixedDateRule(new(1, 1, 1, hour, 0, 0), month, day);
}
