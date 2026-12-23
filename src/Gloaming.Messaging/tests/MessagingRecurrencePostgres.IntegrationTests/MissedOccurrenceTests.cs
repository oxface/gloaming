using System.Text.Json;
using Gloaming.Messaging.Recurrence;
using Gloaming.Messaging.RecurrenceProof;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

// What each missed-occurrence policy stages, within its bounds and from retained progress.
public sealed class MissedOccurrenceTests(PostgreSqlFixture postgres) : RecurrenceProof(postgres)
{
    [Fact]
    public async Task Planning_RepeatedBeforeAnOccurrenceIsDue_StagesOnlyTheNextFutureOne()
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
        await using var read = RecurrenceDatabase.Open(connection);
        var first = await read.Set<DueIntentRow>().OrderBy(row => row.DueAt).FirstAsync(Token);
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
    public async Task CatchUp_OverSeveralMissedOccurrences_StagesAtMostItsBoundPerCallUntilCurrent()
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
    public async Task Skip_AfterMissedOccurrences_OmitsOnlyThoseNotAlreadyStaged(bool armed)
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
    public async Task Coalesce_OverSeveralBoundedCalls_StagesNothingUntilItsFrozenWindowIsExamined()
    {
        var definition = new PlannedSchedule(
            new IntervalRecurrenceCalendar("one-minute-v1", Anchor, TimeSpan.FromMinutes(1)),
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

    [Fact]
    public async Task Planning_AtAnEarlierTimeThanTheLastObservation_ChangesNoProgress()
    {
        var definition = new PlannedSchedule(
            new CronRecurrenceCalendar(
                "v1",
                Anchor,
                "0 1 * * *",
                RecurrenceCronFormat.FiveFields,
                TimeZoneInfo.CreateCustomTimeZone("pinned-zone", TimeSpan.Zero, "zone", "zone"),
                "dataset-one"
            ),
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
    public async Task CatchUp_ResumedAtAnEarlierTime_ContinuesThroughTheRetainedObservation()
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

    [Fact]
    public async Task Planning_BeforeTheAnchor_StagesTheFirstIntervalAfterTheAnchor()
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
    public async Task IntervalRecurrence_PastTheLastRepresentableInstant_StagesNothingMore()
    {
        var anchor = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var definition = new PlannedSchedule(
            new IntervalRecurrenceCalendar("last-v1", anchor, TimeSpan.FromHours(16)),
            MissedOccurrences.CatchUp(2)
        );
        string connection = await SetupAsync(definition);
        Assert.Equal(new(1, 0, false), await PlanAsync(connection, definition, anchor));
        Assert.Equal(
            new(0, 0, false),
            await PlanAsync(connection, definition, anchor.AddHours(23))
        );
        await ExpectedAsync(connection, anchor.AddHours(16));
        await using var read = RecurrenceDatabase.Open(connection);
        var generation = await read.Set<RecurringIntentRow>().SingleAsync(Token);
        Assert.Equal(RecurringIntentState.Active, generation.State);
        Assert.Equal(
            JsonValueKind.Null,
            JsonElement.Parse(generation.Progress).GetProperty("Next").ValueKind
        );
    }

    [Fact]
    public async Task Planning_WithAMaximumExaminedOfZero_IsRejectedAndStagesNothing()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            PlanAsync(connection, definition, Anchor, budget: 0)
        );
        await ExpectedAsync(connection);
    }
}
