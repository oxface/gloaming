using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Gloaming.Messaging.Recurrence;
using Gloaming.Messaging.RecurrenceProof;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

// Which instants a zoned calendar yields, and which calendar inputs bind a stored generation.
public sealed class CalendarTests(PostgreSqlFixture postgres) : RecurrenceProof(postgres)
{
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
    public async Task CronOccurrences_AcrossDaylightGapsAndOverlaps_AreDueAtTheExpectedUtcInstants(
        string zone,
        string expression,
        string anchor,
        string[] expected
    )
    {
        DateTimeOffset start = Parse(anchor);
        var definition = new PlannedSchedule(
            new CronRecurrenceCalendar(
                "indication-v1",
                start,
                expression,
                RecurrenceCronFormat.FiveFields,
                TimeZoneInfo.FindSystemTimeZoneById(zone),
                "test-tzdata-pinned-by-ci"
            ),
            MissedOccurrences.Coalesce
        );
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, start, envelope: Indication);
        foreach (string instant in expected.SkipLast(1))
            await PlanAsync(connection, definition, Parse(instant), envelope: Indication);

        await ExpectedAsync(connection, expected.Select(Parse).ToArray());
        await using var read = RecurrenceDatabase.Open(connection);
        Assert.All(await read.Set<DueIntentRow>().ToArrayAsync(Token), row =>
        {
            Assert.Equal("tenant-indications", row.TenantKey);
            Assert.Equal("growth.review-indicated", row.MessageName);
            Assert.Equal(
                "manager",
                JsonElement.Parse(row.Payload).GetProperty("recipient").GetString()
            );
        });
    }

    [Theory]
    [InlineData("America/New_York", "30 2 * * *", "2026-03-08T00:00:00Z", "2026-03-08T07:00:00Z")]
    [InlineData("Europe/Kyiv", "30 3 * * *", "2026-03-29T00:00:00Z", "2026-03-29T01:00:00Z")]
    public async Task CoalescedOccurrence_InASpringForwardGap_IsDueAtTheFirstInstantAfterTheGap(
        string zone,
        string expression,
        string anchor,
        string expected
    )
    {
        var definition = new PlannedSchedule(
            new CronRecurrenceCalendar(
                "spring-v1",
                Parse(anchor),
                expression,
                RecurrenceCronFormat.FiveFields,
                TimeZoneInfo.FindSystemTimeZoneById(zone),
                "pinned-test-rules"
            ),
            MissedOccurrences.Coalesce
        );
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Parse(expected).AddMinutes(30));
        await using var read = RecurrenceDatabase.Open(connection);
        var elapsed = await read.Set<DueIntentRow>()
            .SingleAsync(row => row.DueAt <= Parse(expected).AddMinutes(30), Token);
        Assert.Equal(Parse(expected), elapsed.DueAt);
    }

    // Each refusing row changes one input of the zone fingerprint; the names row changes only the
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
    public async Task CronGeneration_WithChangedZoneNamesOrRules_IsRejectedOnlyForChangedRules(
        string change,
        bool plans
    )
    {
        string connection = await SetupAsync(Definition(Zone()));
        string progress = await ProgressAsync(connection);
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

        if (plans)
        {
            Assert.Equal(new(1, 0, false), await PlanAsync(connection, Definition(zone), Anchor));
            await ExpectedAsync(connection, Anchor.AddHours(1));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PlanAsync(connection, Definition(zone), Anchor)
            );
            Assert.Equal(progress, await ProgressAsync(connection));
            await ExpectedAsync(connection);
        }

        static PlannedSchedule Definition(TimeZoneInfo zone) =>
            new PlannedSchedule(
                new CronRecurrenceCalendar(
                    "v1",
                    Anchor,
                    "0 1 * * *",
                    RecurrenceCronFormat.FiveFields,
                    zone,
                    "dataset-one"
                ),
                MissedOccurrences.Skip
            );

        // Daylight saving from the first Sunday of March to 25 October, 2026-2027.
        static TimeZoneInfo Zone(
            string name = "zone",
            TimeSpan offset = default,
            DateTime? start = null,
            DateTime? end = null,
            TimeSpan? delta = null,
            TimeSpan offsetDelta = default,
            TimeZoneInfo.TransitionTime? spring = null,
            TimeZoneInfo.TransitionTime? autumn = null
        ) =>
            TimeZoneInfo.CreateCustomTimeZone(
                "pinned-zone",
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

        static TimeZoneInfo.TransitionTime Spring(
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

        static TimeZoneInfo.TransitionTime Fixed(int hour, int month, int day) =>
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new(1, 1, 1, hour, 0, 0), month, day);
    }

    // A generation written by another build differs from this build's only in the version text
    // that build recorded, so substituting that text in the stored row stands in for registering
    // there. Only a recorded version can make the substitution change the row.
    [Theory]
    [InlineData("interval", "runtime", true)]
    [InlineData("interval", "evaluator", true)]
    [InlineData("cron", "runtime", true)]
    [InlineData("cron", "evaluator", false)]
    public async Task Generation_WrittenByAnotherBuild_IsRejectedOnlyForACronEvaluatorVersion(
        string kind,
        string written,
        bool plans
    )
    {
        var definition = kind switch
        {
            "interval" => Interval(MissedOccurrences.Skip),
            "cron" => new PlannedSchedule(
                new CronRecurrenceCalendar(
                    "v1",
                    Anchor,
                    "0 1 * * *",
                    RecurrenceCronFormat.FiveFields,
                    TimeZoneInfo.CreateCustomTimeZone("pinned-zone", TimeSpan.Zero, "zone", "zone"),
                    "dataset-one"
                ),
                MissedOccurrences.Skip
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        string current = written switch
        {
            "runtime" => RuntimeInformation.FrameworkDescription,
            "evaluator" => typeof(Cronos.CronExpression)
                .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
                .InformationalVersion,
            _ => throw new ArgumentOutOfRangeException(nameof(written)),
        };
        string other = written == "runtime" ? ".NET 0.0.0" : "0.0.1";
        Assert.NotEqual(other, current);
        string connection = await SetupAsync(definition);
        bool recorded;
        await using (var read = RecurrenceDatabase.Open(connection))
            recorded = (
                await read.Set<RecurringIntentRow>().SingleAsync(Token)
            ).Definition.Contains(JsonEncoded(current), StringComparison.Ordinal);
        await UpdateAsync(
            connection,
            $"definition = replace(definition, '{JsonEncoded(current)}', '{other}')"
        );

        if (plans)
        {
            Assert.Equal(new(1, 0, false), await PlanAsync(connection, definition, Anchor));
            await ExpectedAsync(
                connection,
                kind == "interval" ? Anchor.AddMinutes(5) : Anchor.AddHours(1)
            );
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PlanAsync(connection, definition, Anchor)
            );
            await ExpectedAsync(connection);
        }

        Assert.Equal(!plans, recorded);

        // The serializer's default encoder escapes characters such as '+', once in the calendar's
        // descriptor and again in the definition that holds it.
        static string JsonEncoded(string value) => Escaped(Escaped(value));

        static string Escaped(string value) => JsonSerializer.Serialize(value)[1..^1];
    }

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static OutgoingMessage Indication(RecurringOccurrence occurrence) =>
        new(
            occurrence.MessageId,
            "growth",
            "growth.review-indicated",
            2,
            JsonSerializer.SerializeToElement(
                new { recipient = "manager", nominal = occurrence.DueAt }
            ),
            "tenant-indications"
        );
}
