using System.Data.Common;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.RecurrenceProof;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

public sealed class RecurrenceTests(PostgreSqlFixture postgres)
{
    private const string InvalidProgress = "Unsupported or invalid retained recurrence progress.";
    private const string Row = "row_to_json(intents)::text";
    private const string Shape =
        "Keep the RecurringIntentRecord table, key, columns, foreign keys, indexes and check constraints that ConfigurePostgresRecurrence maps; a context may only add indexes, check constraints and annotations.";
    private const string Filtered = "Recurrence generations accept no query filters.";
    private const string OccurrencesFiltered =
        "Remove the query filters declared on DueIntentRecord: release locks a bounded batch before EF filters apply. Select work by scope key and restrict rows with PostgreSQL row-level security.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Anchor = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly RecurringIntentKey Key = new(
        "maintenance",
        Guid.Parse("00000000-0000-0000-0000-000000000051"),
        Guid.Parse("00000000-0000-0000-0000-000000000052")
    );

    [Fact]
    public async Task ElapsedMaintenanceArmsOnlyOneFutureOccurrenceAcrossRepeatedEarlyPolls()
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        Assert.Equal(new(1, 0, false), await PlanAsync(connection, definition, Anchor));
        Assert.Equal(new(0, 0, false), await PlanAsync(connection, definition, Anchor));
        Assert.Equal(
            new(0, 0, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(4))
        );
        await ExpectedAsync(connection, Anchor.AddMinutes(5));
        Assert.Equal(
            new(1, 0, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(5))
        );
        await ExpectedAsync(connection, Anchor.AddMinutes(5), Anchor.AddMinutes(10));
        await using var read = Open(connection);
        var first = await read.Set<DueIntentRecord>().OrderBy(row => row.DueAt).FirstAsync(Token);
        Assert.Null(first.TenantKey);
        Assert.Equal(Guid.Parse("d9e36c33-cdad-76b7-c7dc-27b1af089f87"), first.MessageId);
        Assert.Equal(Guid.Parse("a8c130de-fc40-fc6b-1971-075f23057b7d"), first.OccurrenceId);
        Assert.Equal(Guid.Parse("22409c99-f391-4b7f-97fb-c3fd557bc02a"), first.ScheduleId);
        Assert.Equal("maintenance.rotate", first.MessageName);
        Assert.Equal(
            "storage",
            JsonElement.Parse(first.Payload).GetProperty("partition").GetString()
        );
    }

    [Fact]
    public async Task CatchUpRestartsFromCommittedProgressAndRespectsItsEmissionBound()
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        Assert.Equal(
            new(2, 2, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(25))
        );
        await ExpectedAsync(connection, Anchor.AddMinutes(5), Anchor.AddMinutes(10));
        Assert.Equal(
            new(2, 2, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(25))
        );
        Assert.Equal(
            new(2, 1, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(25))
        );
        Assert.Equal(
            new(0, 0, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(25))
        );
        await ExpectedAsync(
            connection,
            Enumerable.Range(1, 6).Select(index => Anchor.AddMinutes(index * 5)).ToArray()
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkipOmitsOnlyUnplannedOccurrencesAndRetainsAnAlreadyArmedDelivery(bool armed)
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        if (armed)
            await PlanAsync(connection, definition, Anchor);

        Assert.Equal(
            new(1, 0, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(25))
        );
        await ExpectedAsync(
            connection,
            armed ? [Anchor.AddMinutes(5), Anchor.AddMinutes(30)] : [Anchor.AddMinutes(30)]
        );
    }

    [Fact]
    public async Task CoalesceFreezesItsWindowAndPublishesNoPartialCandidate()
    {
        var definition = RecurrenceDefinition.Every(
            "one-minute-v1",
            Anchor,
            TimeSpan.FromMinutes(1),
            MissedOccurrences.Coalesce
        );
        string connection = await SetupAsync(definition);
        Assert.Equal(
            new(0, 3, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(12), 3)
        );
        await ExpectedAsync(connection);
        Assert.Equal(
            new(0, 3, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(20), 3)
        );
        Assert.Equal(
            new(0, 3, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(20), 3)
        );
        await ExpectedAsync(connection);
        Assert.Equal(
            new(1, 3, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(20), 3)
        );
        await ExpectedAsync(connection, Anchor.AddMinutes(12));
        Assert.Equal(
            new(0, 3, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(20), 3)
        );
        Assert.Equal(
            new(0, 3, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(20), 3)
        );
        Assert.Equal(
            new(2, 2, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(20), 3)
        );
        await ExpectedAsync(
            connection,
            Anchor.AddMinutes(12),
            Anchor.AddMinutes(20),
            Anchor.AddMinutes(21)
        );
    }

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
    public async Task ZonedIndicationsRetainIndependentUtcExpectationsThroughGapsAndBothOverlapOffsets(
        string zone,
        string expression,
        string anchor,
        string[] expected
    )
    {
        DateTimeOffset start = Parse(anchor);
        var definition = RecurrenceDefinition.Cron(
            "indication-v1",
            start,
            expression,
            RecurrenceCronFormat.FiveFields,
            TimeZoneInfo.FindSystemTimeZoneById(zone),
            "test-tzdata-pinned-by-ci",
            MissedOccurrences.Coalesce
        );
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, start, envelope: Indication);
        foreach (string instant in expected.SkipLast(1))
            await PlanAsync(connection, definition, Parse(instant), envelope: Indication);

        await ExpectedAsync(connection, expected.Select(Parse).ToArray());
        await using var read = Open(connection);
        Assert.All(await read.Set<DueIntentRecord>().ToArrayAsync(Token), row =>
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
    public async Task CoalesceUsesTheActualForwardSpringOccurrenceInsteadOfTheInvalidPriorSecond(
        string zone,
        string expression,
        string anchor,
        string expected
    )
    {
        var definition = RecurrenceDefinition.Cron(
            "spring-v1",
            Parse(anchor),
            expression,
            RecurrenceCronFormat.FiveFields,
            TimeZoneInfo.FindSystemTimeZoneById(zone),
            "pinned-test-rules",
            MissedOccurrences.Coalesce
        );
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Parse(expected).AddMinutes(30));
        await using var read = Open(connection);
        var elapsed = await read.Set<DueIntentRecord>()
            .SingleAsync(row => row.DueAt <= Parse(expected).AddMinutes(30), Token);
        Assert.Equal(Parse(expected), elapsed.DueAt);
    }

    [Fact]
    public async Task AnEarlierObservationPlansAtTheRetainedOneWithoutMovingItBack()
    {
        var definition = RecurrenceDefinition.Cron(
            "v1",
            Anchor,
            "0 1 * * *",
            RecurrenceCronFormat.FiveFields,
            TimeZoneInfo.CreateCustomTimeZone("pinned-zone", TimeSpan.Zero, "zone", "zone"),
            "dataset-one",
            MissedOccurrences.Skip
        );
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Anchor);
        string progress = await ProgressAsync(connection);

        Assert.Equal(
            new(0, 0, false),
            await PlanAsync(connection, definition, Anchor.AddTicks(-10))
        );
        Assert.Equal(progress, await ProgressAsync(connection));
        await ExpectedAsync(connection, Anchor.AddHours(1));
    }

    [Fact]
    public async Task AnEarlierObservationContinuesAnUnfinishedCatchUpThroughTheRetainedOne()
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        Assert.Equal(
            new(2, 2, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(25))
        );
        Assert.Equal(
            new(2, 2, true),
            await PlanAsync(connection, definition, Anchor.AddMinutes(1))
        );
        await ExpectedAsync(
            connection,
            Enumerable.Range(1, 4).Select(index => Anchor.AddMinutes(index * 5)).ToArray()
        );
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
    public async Task OnlyChangedZoneRulesRefuseACronGenerationBeforeAnyProgressChanges(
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
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PlanAsync(connection, Definition(zone), Anchor)
            );
            Assert.Equal(
                "The retained recurrence definition, evaluator or rule version differs. Stop it and explicitly select a new generation.",
                refusal.Message
            );
            Assert.Equal(progress, await ProgressAsync(connection));
            await ExpectedAsync(connection);
        }

        static RecurrenceDefinition Definition(TimeZoneInfo zone) =>
            RecurrenceDefinition.Cron(
                "v1",
                Anchor,
                "0 1 * * *",
                RecurrenceCronFormat.FiveFields,
                zone,
                "dataset-one",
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
    public async Task OnlyInputsThatChangeTheScheduleBindAGenerationToItsBuild(
        string kind,
        string written,
        bool plans
    )
    {
        var definition = kind switch
        {
            "interval" => Interval(MissedOccurrences.Skip),
            "cron" => RecurrenceDefinition.Cron(
                "v1",
                Anchor,
                "0 1 * * *",
                RecurrenceCronFormat.FiveFields,
                TimeZoneInfo.CreateCustomTimeZone("pinned-zone", TimeSpan.Zero, "zone", "zone"),
                "dataset-one",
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
        await using (var read = Open(connection))
            recorded = (
                await read.Set<RecurringIntentRecord>().SingleAsync(Token)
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

        // The serializer's default encoder escapes characters such as '+' in the stored text.
        static string JsonEncoded(string value) => JsonSerializer.Serialize(value)[1..^1];
    }

    [Fact]
    public async Task PlanningObservedBeforeTheAnchorArmsTheFirstIntervalAfterIt()
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        Assert.Equal(
            new(1, 0, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(-12))
        );
        await ExpectedAsync(connection, Anchor.AddMinutes(5));
        Assert.Equal(new(0, 0, false), await PlanAsync(connection, definition, Anchor));
        await ExpectedAsync(connection, Anchor.AddMinutes(5));
    }

    [Fact]
    public async Task AnIntervalThatWouldPassTheLastRepresentableInstantEndsWithoutMoreWork()
    {
        var anchor = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var definition = RecurrenceDefinition.Every(
            "last-v1",
            anchor,
            TimeSpan.FromHours(16),
            MissedOccurrences.CatchUp(2)
        );
        string connection = await SetupAsync(definition);
        Assert.Equal(new(1, 0, false), await PlanAsync(connection, definition, anchor));
        Assert.Equal(
            new(0, 0, false),
            await PlanAsync(connection, definition, anchor.AddHours(23))
        );
        await ExpectedAsync(connection, anchor.AddHours(16));
        await using var read = Open(connection);
        var generation = await read.Set<RecurringIntentRecord>().SingleAsync(Token);
        Assert.Equal(RecurringIntentState.Active, generation.State);
        Assert.Equal(
            JsonValueKind.Null,
            JsonElement.Parse(generation.Progress).GetProperty("Next").ValueKind
        );
    }

    [Fact]
    public async Task CompetingPlannersObserveOneCommittedFutureOccurrence()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var first = Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        var firstPlan = await new PostgresRecurringIntents<RecurrenceDatabase>(
            first,
            RecurrenceDatabase.Outbox
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
        var second = PlanAsync(connection, definition, Anchor);
        await WaitForLockAsync(connection);
        Assert.False(second.IsCompleted);
        await first.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        Assert.Equal(1, firstPlan.Staged);
        Assert.Equal(0, (await second).Staged);
        await ExpectedAsync(connection, Anchor.AddMinutes(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeRollbackRestoresBothProgressAndFiniteOccurrences(bool save)
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        string progress;
        await using (var read = Open(connection))
            progress = (await read.Set<RecurringIntentRecord>().SingleAsync(Token)).Progress;

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new PostgresRecurringIntents<RecurrenceDatabase>(
                database,
                RecurrenceDatabase.Outbox
            ).PlanAsync(Key, definition, Anchor.AddMinutes(10), 100, Maintenance, Token);
            if (save)
                await database.SaveChangesAsync(Token);

            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection);
        await using (var read = Open(connection))
            Assert.Equal(
                progress,
                (await read.Set<RecurringIntentRecord>().SingleAsync(Token)).Progress
            );

        await PlanAsync(connection, definition, Anchor.AddMinutes(10));
        await ExpectedAsync(connection, Anchor.AddMinutes(5), Anchor.AddMinutes(10));
    }

    [Theory]
    [InlineData(false, "progress")]
    [InlineData(true, "progress")]
    [InlineData(false, "occurrence")]
    [InlineData(true, "occurrence")]
    [InlineData(false, "accept")]
    [InlineData(true, "accept")]
    [InlineData(false, "detach")]
    [InlineData(true, "detach")]
    [InlineData(false, "clear")]
    [InlineData(true, "clear")]
    public async Task NeitherParticipantCanDisappearFromTheSameSave(bool asynchronous, string fault)
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresRecurringIntents<RecurrenceDatabase>(
            database,
            RecurrenceDatabase.Outbox
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
        if (fault == "progress")
            database.ChangeTracker.Entries<RecurringIntentRecord>().Single().State =
                EntityState.Unchanged;
        else if (fault == "occurrence")
            database.ChangeTracker.Entries<DueIntentRecord>().Single().State =
                EntityState.Unchanged;
        else if (fault == "accept")
            database.ChangeTracker.AcceptAllChanges();
        else if (fault == "detach")
            database.ChangeTracker.Entries<RecurringIntentRecord>().Single().State =
                EntityState.Detached;
        else
            database.ChangeTracker.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(database, asynchronous)
        );
        await transaction.RollbackAsync(Token);
        await ExpectedAsync(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoneNativeSavepointCannotMasqueradeAsSavedProgress(bool asynchronous)
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.CreateSavepointAsync("before", Token);
        await new PostgresRecurringIntents<RecurrenceDatabase>(
            database,
            RecurrenceDatabase.Outbox
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
        await SaveAsync(database, asynchronous);
        await transaction.RollbackToSavepointAsync("before", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(database, asynchronous)
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GenuineNativeSavedProgressSupportsExplicitAcceptanceAndRepeatedSaves(
        bool asynchronous,
        bool accept
    )
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresRecurringIntents<RecurrenceDatabase>(
            database,
            RecurrenceDatabase.Outbox
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
        Assert.Equal(2, await SaveAsync(database, asynchronous, accept));
        if (!accept)
            database.ChangeTracker.AcceptAllChanges();

        Assert.Equal(0, await SaveAsync(database, asynchronous));
        await transaction.CommitAsync(Token);
        await ExpectedAsync(connection, Anchor.AddMinutes(5));
    }

    [Fact]
    public async Task LostCommitResponseIsRecoveredByReadingRetainedProgressWithStableIdentities()
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        Guid[] proposed;
        await using (var database = Open(connection, new LoseResponse()))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new PostgresRecurringIntents<RecurrenceDatabase>(
                database,
                RecurrenceDatabase.Outbox
            ).PlanAsync(Key, definition, Anchor.AddMinutes(10), 100, Maintenance, Token);
            proposed = database
                .ChangeTracker.Entries<DueIntentRecord>()
                .Select(entry => entry.Entity.MessageId)
                .Order()
                .ToArray();
            await database.SaveChangesAsync(Token);
            await Assert.ThrowsAsync<IOException>(() => transaction.CommitAsync(Token));
        }

        // Fresh observation advances from committed progress rather than re-enqueuing either retained occurrence.
        await PlanAsync(connection, definition, Anchor.AddMinutes(10));
        await using var read = Open(connection);
        Assert.Equal(3, await read.Set<DueIntentRecord>().CountAsync(Token));
        Assert.Equal(
            proposed,
            await read.Set<DueIntentRecord>()
                .Where(row => row.DueAt <= Anchor.AddMinutes(10))
                .Select(row => row.MessageId)
                .Order()
                .ToArrayAsync(Token)
        );
        await ExpectedAsync(
            connection,
            Anchor.AddMinutes(5),
            Anchor.AddMinutes(10),
            Anchor.AddMinutes(15)
        );
    }

    // The locked generation read tracks its row whatever the context's query tracking default,
    // so planning and stopping save under NoTracking defaults too.
    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public async Task StopIsBoundedResumableAndReleasedWorkRemainsIrrevocable(
        QueryTrackingBehavior tracking
    )
    {
        var definition = Interval(MissedOccurrences.CatchUp(3));
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Anchor.AddMinutes(15), tracking: tracking);
        await WriteAsync(
            connection,
            async database =>
            {
                Assert.Single(
                    await new PostgresDueIntents<RecurrenceDatabase>(
                        database,
                        RecurrenceDatabase.Outbox
                    ).ReleaseAsync(Key.ScopeKey, Anchor.AddMinutes(5), 1, Token)
                );
                return true;
            },
            tracking
        );
        Assert.Equal(new(1, true), await StopAsync(connection, 1, tracking));
        Assert.Equal(
            new(0, 0, false),
            await PlanAsync(connection, definition, Anchor.AddDays(1), tracking: tracking)
        );
        Assert.Equal(new(1, false), await StopAsync(connection, 1, tracking));
        Assert.Equal(new(0, false), await StopAsync(connection, 1, tracking));
        await using var read = Open(connection);
        Assert.Equal(
            RecurringIntentState.Stopped,
            (await read.Set<RecurringIntentRecord>().SingleAsync(Token)).State
        );
        Assert.Equal(
            2,
            await read.Set<DueIntentRecord>()
                .CountAsync(row => row.State == DueIntentState.Cancelled, Token)
        );
        Assert.Equal(
            1,
            await read.Set<DueIntentRecord>()
                .CountAsync(row => row.State == DueIntentState.Released, Token)
        );
        Assert.Equal(1, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Fact]
    public async Task ChangedGenerationRetainsOldIdentityAndRejectsOldPlanning()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Anchor);
        await StopAsync(connection, 100);
        var replacement = new RecurringIntentKey(
            Key.ScopeKey,
            Key.ScheduleId,
            Guid.Parse("00000000-0000-0000-0000-000000000053")
        );
        await WriteAsync(connection, database =>
        {
            new PostgresRecurringIntents<RecurrenceDatabase>(
                database,
                RecurrenceDatabase.Outbox
            ).Register(replacement, definition);
            return Task.FromResult(true);
        });
        await WriteAsync(connection, database =>
            new PostgresRecurringIntents<RecurrenceDatabase>(
                database,
                RecurrenceDatabase.Outbox
            ).PlanAsync(replacement, definition, Anchor, 100, Maintenance, Token)
        );
        Assert.Equal(new(0, 0, false), await PlanAsync(connection, definition, Anchor));
        await using var read = Open(connection);
        var rows = await read.Set<DueIntentRecord>().ToArrayAsync(Token);
        Assert.Equal(2, rows.Length);
        Assert.Equal(2, rows.Select(row => row.MessageId).Distinct().Count());
        Assert.Equal(2, rows.Select(row => row.OccurrenceId).Distinct().Count());
        Assert.Equal(2, rows.Select(row => row.ScheduleId).Distinct().Count());
        Assert.Equal(1, rows.Count(row => row.State == DueIntentState.Cancelled));
        Assert.Equal(1, rows.Count(row => row.State == DueIntentState.Pending));
    }

    // Direct SQL can retain progress that planning cannot rebuild. Planning refuses it with
    // InvalidDataException before any change; stopping reads no progress, so it still disposes
    // the generation and its pending occurrences.
    [Theory]
    [InlineData("malformed")]
    [InlineData("null")]
    [InlineData("protocol")]
    [InlineData("offset")]
    [InlineData("inconsistent")]
    public async Task UnreadableProgressRefusesPlanningButStopStillDisposesTheGeneration(
        string defect
    )
    {
        (string progress, string message, Type? inner) = defect switch
        {
            "malformed" => ("'not json'", InvalidProgress, typeof(JsonException)),
            "null" => ("'null'", InvalidProgress, null),
            "protocol" => (Retained("'{Protocol}', '2'"), InvalidProgress, null),
            "offset" => (
                Retained("'{Observed}', '\"2026-11-04T01:10:00+01:00\"'"),
                InvalidProgress,
                typeof(ArgumentException)
            ),
            "inconsistent" => (
                Retained("'{Candidate}', '\"2026-11-04T00:05:00+00:00\"'"),
                "Inconsistent retained recurrence progress.",
                null
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        var definition = Interval(MissedOccurrences.CatchUp(3));
        string connection = await SetupAsync(definition);
        Assert.Equal(
            new(3, 2, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(10))
        );
        await UpdateAsync(connection, $"progress = {progress}");
        string retained = await DigestAsync(connection, "progress");
        string row = await DigestAsync(connection, Row);

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PlanAsync(connection, definition, Anchor.AddMinutes(20))
        );
        Assert.Equal(message, refused.Message);
        if (inner is null)
            Assert.Null(refused.InnerException);
        else
            Assert.IsAssignableFrom(inner, refused.InnerException);

        Assert.Equal(row, await DigestAsync(connection, Row));
        Assert.Equal(new(3, false), await StopAsync(connection, 100));
        await using var read = Open(connection);
        var stopped = await read.Set<RecurringIntentRecord>().SingleAsync(Token);
        Assert.Equal(RecurringIntentState.Stopped, stopped.State);
        Assert.Equal(retained, await DigestAsync(connection, "progress"));
        Assert.All(await read.Set<DueIntentRecord>().ToArrayAsync(Token), occurrence =>
            Assert.Equal(DueIntentState.Cancelled, occurrence.State)
        );
        Assert.Empty(await read.Set<OutboxRow>().ToArrayAsync(Token));

        static string Retained(string change) => $"jsonb_set(progress::jsonb, {change})::text";
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4097)]
    public async Task UnboundedPlanningIsRejectedBeforeProgress(int budget)
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            PlanAsync(connection, definition, Anchor, budget)
        );
        await ExpectedAsync(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeConstraintFailureRollsBackPlanningAndFreshRecoveryStagesTheOriginalIdentity(
        bool asynchronous
    )
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        Guid proposed;
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new PostgresRecurringIntents<RecurrenceDatabase>(
                database,
                RecurrenceDatabase.Outbox
            ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
            proposed = database.ChangeTracker.Entries<DueIntentRecord>().Single().Entity.MessageId;
            database.Add(new MaintenanceProbe { Id = 1 });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
                SaveAsync(database, asynchronous)
            );
            Assert.Equal(
                PostgresErrorCodes.NotNullViolation,
                Assert.IsType<PostgresException>(failure.InnerException).SqlState
            );
            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection);
        await PlanAsync(connection, definition, Anchor);
        await using var read = Open(connection);
        Assert.Equal(proposed, (await read.Set<DueIntentRecord>().SingleAsync(Token)).MessageId);
        Assert.Equal(0, await read.Set<MaintenanceProbe>().CountAsync(Token));
    }

    [Fact]
    public async Task CancellationOfAnActuallyBlockedPlannerLeavesNoProgressAndFreshRecoveryWorks()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var first = Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        await new PostgresRecurringIntents<RecurrenceDatabase>(
            first,
            RecurrenceDatabase.Outbox
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
        await using var second = Open(connection);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var blocked = new PostgresRecurringIntents<RecurrenceDatabase>(
            second,
            RecurrenceDatabase.Outbox
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, cancelled.Token);
        await WaitForLockAsync(connection);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        await secondTransaction.RollbackAsync(Token);
        await transaction.RollbackAsync(Token);
        await ExpectedAsync(connection);
        Assert.Equal(1, (await PlanAsync(connection, definition, Anchor)).Staged);
    }

    [Fact]
    public async Task StopWaitsForTheLastPlannerAndCancelsItsCommittedOccurrence()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var first = Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        await new PostgresRecurringIntents<RecurrenceDatabase>(
            first,
            RecurrenceDatabase.Outbox
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
        var stop = StopAsync(connection, 1);
        await WaitForLockAsync(connection);
        await first.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        Assert.Equal(new(1, false), await stop);
        Assert.Equal(new(0, 0, false), await PlanAsync(connection, definition, Anchor.AddDays(1)));
        await using var read = Open(connection);
        Assert.Equal(
            DueIntentState.Cancelled,
            (await read.Set<DueIntentRecord>().SingleAsync(Token)).State
        );
    }

    [Fact]
    public async Task StopRacingALockedReleaseRetainsTheIrrevocableOutbox()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Anchor);
        await using var release = Open(connection);
        await using var transaction = await release.Database.BeginTransactionAsync(Token);
        Assert.Single(
            await new PostgresDueIntents<RecurrenceDatabase>(
                release,
                RecurrenceDatabase.Outbox
            ).ReleaseAsync(Key.ScopeKey, Anchor.AddMinutes(5), 1, Token)
        );
        var stop = StopAsync(connection, 1);
        await WaitForLockAsync(connection);
        await release.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        Assert.Equal(new(0, false), await stop);
        await using var read = Open(connection);
        Assert.Equal(
            DueIntentState.Released,
            (await read.Set<DueIntentRecord>().SingleAsync(Token)).State
        );
        Assert.Equal(
            RecurringIntentState.Stopped,
            (await read.Set<RecurringIntentRecord>().SingleAsync(Token)).State
        );
        Assert.Equal(1, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Theory]
    [InlineData("generation-filter", Filtered)]
    [InlineData("finite-filter", OccurrencesFiltered)]
    [InlineData("key", Shape)]
    [InlineData("revision-token", Shape)]
    [InlineData("revision-type", Shape)]
    [InlineData("progress-type", Shape)]
    [InlineData("column", Shape)]
    [InlineData("scope-collation", Shape)]
    [InlineData("definition-length", Shape)]
    [InlineData("state-check-constraint", Shape)]
    public void UnsupportedRecurrenceModelsFailBeforeAnyConnection(string fault, string message)
    {
        using var database = new FaultyDatabase(
            new DbContextOptionsBuilder<FaultyDatabase>()
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .ReplaceService<IModelCacheKeyFactory, FaultyModelKey>()
                .Options,
            fault
        );
        Assert.Equal(
            message,
            Assert
                .Throws<InvalidOperationException>(() =>
                    new PostgresRecurringIntents<FaultyDatabase>(
                        database,
                        new PostgresOutbox<FaultyDatabase>(RecurrenceDatabase.OutboxTable)
                    )
                )
                .Message
        );
    }

    [Fact]
    public void SupportedRecurrenceModelNeedsNoConnection()
    {
        using var database = Open("Host=unused;Database=unused;Username=unused");
        _ = new PostgresRecurringIntents<RecurrenceDatabase>(database, RecurrenceDatabase.Outbox);
    }

    [Fact]
    public async Task RegisteredCapabilityUsesOnlyCancellableAsyncStoredEvidenceReads()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        var services = new ServiceCollection();
        services.AddPostgresRecurrence<RegisteredDatabase>();
        await using var provider = services.BuildServiceProvider();
        var interceptor = new AsyncReadsOnly();
        var options = new DbContextOptionsBuilder<RegisteredDatabase>()
            .UseNpgsql(connection)
            .AddInterceptors(interceptor);
        options.ConfigureGloamingCapabilities<RegisteredDatabase>(provider);
        await using var database = new RegisteredDatabase(options.Options);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresRecurringIntents<RegisteredDatabase>(
            database,
            new PostgresOutbox<RegisteredDatabase>(RecurrenceDatabase.OutboxTable)
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
        await database.SaveChangesAsync(Token);
        int before = interceptor.Reads;
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        Assert.Equal(before + 2, interceptor.Reads);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            database.SaveChangesAsync(cancelled.Token)
        );
        await transaction.RollbackAsync(Token);
        await ExpectedAsync(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacingOriginalProgressCannotOmitItFromTheNativeUpdate(bool asynchronous)
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresRecurringIntents<RecurrenceDatabase>(
            database,
            RecurrenceDatabase.Outbox
        ).PlanAsync(Key, definition, Anchor, 10, Maintenance, Token);
        var progress = database
            .ChangeTracker.Entries<RecurringIntentRecord>()
            .Single()
            .Property(row => row.Progress);
        progress.OriginalValue = progress.CurrentValue;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(database, asynchronous)
        );
        await transaction.RollbackAsync(Token);
        await ExpectedAsync(connection);
    }

    private async Task<string> SetupAsync(RecurrenceDefinition definition)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(RecurrenceDatabase.OutboxTable, Token);
        }

        await WriteAsync(connection, database =>
        {
            new PostgresRecurringIntents<RecurrenceDatabase>(
                database,
                RecurrenceDatabase.Outbox
            ).Register(Key, definition);
            return Task.FromResult(true);
        });
        return connection;
    }

    private static RecurrenceDefinition Interval(MissedOccurrences missed) =>
        RecurrenceDefinition.Every("rotation-v1", Anchor, TimeSpan.FromMinutes(5), missed);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static OutgoingMessage Maintenance(RecurringOccurrence occurrence) =>
        new(
            occurrence.MessageId,
            "storage-worker",
            "maintenance.rotate",
            1,
            JsonSerializer.SerializeToElement(
                new { partition = "storage", nominal = occurrence.DueAt }
            )
        );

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

    private static RecurrenceDatabase Open(string connection, params IInterceptor[] interceptors) =>
        RecurrenceDatabase.Open(connection, interceptors);

    private static RecurrenceDatabase Open(
        string connection,
        QueryTrackingBehavior tracking,
        params IInterceptor[] interceptors
    ) => RecurrenceDatabase.Open(connection, tracking, interceptors);

    private static Task<RecurrencePlan> PlanAsync(
        string connection,
        RecurrenceDefinition definition,
        DateTimeOffset observed,
        int budget = 100,
        Func<RecurringOccurrence, OutgoingMessage>? envelope = null,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll
    ) =>
        WriteAsync(
            connection,
            database =>
                new PostgresRecurringIntents<RecurrenceDatabase>(
                    database,
                    RecurrenceDatabase.Outbox
                ).PlanAsync(Key, definition, observed, budget, envelope ?? Maintenance, Token),
            tracking
        );

    private static Task<RecurrenceStop> StopAsync(
        string connection,
        int maximum,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll
    ) =>
        WriteAsync(
            connection,
            database =>
                new PostgresRecurringIntents<RecurrenceDatabase>(
                    database,
                    RecurrenceDatabase.Outbox
                ).StopAsync(Key, maximum, Token),
            tracking
        );

    private static async Task<T> WriteAsync<T>(
        string connection,
        Func<RecurrenceDatabase, Task<T>> operation,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll
    )
    {
        await using var database = Open(connection, tracking);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var result = await operation(database);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    private static Task<int> SaveAsync(
        RecurrenceDatabase database,
        bool asynchronous,
        bool accept = true
    ) =>
        asynchronous
            ? database.SaveChangesAsync(accept, Token)
            : Task.FromResult(database.SaveChanges(accept));

    private static async Task ExpectedAsync(string connection, params DateTimeOffset[] expected)
    {
        await using var read = Open(connection);
        var rows = await read.Set<DueIntentRecord>().OrderBy(row => row.DueAt).ToArrayAsync(Token);
        Assert.Equal(expected, rows.Select(row => row.DueAt));
        Assert.Equal(rows.Length, rows.Select(row => row.MessageId).Distinct().Count());
    }

    private static async Task<string> ProgressAsync(string connection)
    {
        await using var read = Open(connection);
        return (await read.Set<RecurringIntentRecord>().SingleAsync(Token)).Progress;
    }

    // Replaces retained columns of the single generation directly, as another writer could.
    private static async Task UpdateAsync(string connection, string assignment)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"UPDATE recurrence.recurring_intents SET {assignment}",
            database
        );
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
    }

    private static async Task<string> DigestAsync(string connection, string expression)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"SELECT md5({expression}) FROM recurrence.recurring_intents intents",
            database
        );
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }

    private static async Task WaitForLockAsync(string connection)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
            observer
        );
        while ((long)(await command.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(25, deadline.Token);
    }

    private sealed class RegisteredDatabase(DbContextOptions<RegisteredDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigurePostgresDueIntents("recurrence");
            model.ConfigurePostgresRecurrence("recurrence");
        }
    }

    private sealed class FaultyDatabase(DbContextOptions<FaultyDatabase> options, string fault)
        : DbContext(options)
    {
        internal string Fault => fault;

        protected override void OnModelCreating(ModelBuilder model)
        {
            var finite = model.ConfigurePostgresDueIntents("recurrence");
            var row = model.ConfigurePostgresRecurrence("recurrence");
            switch (fault)
            {
                case "generation-filter":
                    row.HasQueryFilter("wrong-generation", value =>
                        value.State == RecurringIntentState.Active
                    );
                    break;
                case "finite-filter":
                    finite.HasQueryFilter("wrong-finite", value =>
                        value.State == DueIntentState.Pending
                    );
                    break;
                case "key":
                    row.HasKey(value => new { value.ScopeKey, value.ScheduleId });
                    break;
                case "revision-token":
                    row.Property(value => value.Revision).IsConcurrencyToken(false);
                    break;
                case "revision-type":
                    row.Property(value => value.Revision).HasColumnType("numeric");
                    break;
                case "progress-type":
                    row.Property(value => value.Progress).HasColumnType("jsonb");
                    break;
                case "column":
                    row.Property(value => value.Progress).HasColumnName("different");
                    break;
                case "scope-collation":
                    row.Property(value => value.ScopeKey).UseCollation("default");
                    break;
                case "definition-length":
                    row.Property(value => value.Definition).HasMaxLength(1024);
                    break;
                case "state-check-constraint":
                    row.Metadata.RemoveCheckConstraint("ck_recurrence_state");
                    break;
            }
        }
    }

    private sealed class FaultyModelKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((FaultyDatabase)context).Fault, designTime);
    }

    private sealed class AsyncReadsOnly : DbCommandInterceptor
    {
        internal int Reads { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        ) => throw new InvalidOperationException("This consumer allows async native reads only.");

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Reads++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class LoseResponse : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => throw new IOException("Native commit completed; acknowledgement was lost.");
    }
}
