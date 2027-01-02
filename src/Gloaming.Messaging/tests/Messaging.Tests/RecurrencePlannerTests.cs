using Gloaming.Messaging.Cronos;

namespace Gloaming.Messaging.Tests;

// What each missed-occurrence policy stages, within its bounds and from retained progress. Every
// call reads the progress the previous one wrote, as a stored generation does.
public sealed class RecurrencePlannerTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Planning_RepeatedBeforeAnOccurrenceIsDue_StagesOnlyTheNextFutureOne()
    {
        var generation = Interval(MissedOccurrences.CatchUp(2));
        Assert.Equal(new(1, 0, false), generation.Plan(Anchor));
        Assert.Equal(new(0, 0, false), generation.Plan(Anchor));
        Assert.Equal(new(0, 0, false), generation.Plan(Anchor.AddMinutes(4)));
        Assert.Equal([Anchor.AddMinutes(5)], generation.Staged);
        Assert.Equal(new(1, 0, false), generation.Plan(Anchor.AddMinutes(5)));
        Assert.Equal([Anchor.AddMinutes(5), Anchor.AddMinutes(10)], generation.Staged);
    }

    [Fact]
    public void CatchUp_OverSeveralMissedOccurrences_StagesAtMostItsBoundPerCallUntilCurrent()
    {
        var generation = Interval(MissedOccurrences.CatchUp(2));
        Assert.Equal(new(2, 2, true), generation.Plan(Anchor.AddMinutes(25)));
        Assert.Equal([Anchor.AddMinutes(5), Anchor.AddMinutes(10)], generation.Staged);
        Assert.Equal(new(2, 2, true), generation.Plan(Anchor.AddMinutes(25)));
        Assert.Equal(new(2, 1, false), generation.Plan(Anchor.AddMinutes(25)));
        Assert.Equal(new(0, 0, false), generation.Plan(Anchor.AddMinutes(25)));
        Assert.Equal(
            Enumerable.Range(1, 6).Select(index => Anchor.AddMinutes(index * 5)),
            generation.Staged
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Skip_AfterMissedOccurrences_OmitsOnlyThoseNotAlreadyStaged(bool armed)
    {
        var generation = Interval(MissedOccurrences.Skip);
        if (armed)
            generation.Plan(Anchor);

        Assert.Equal(new(1, 0, false), generation.Plan(Anchor.AddMinutes(25)));
        Assert.Equal(
            armed ? [Anchor.AddMinutes(5), Anchor.AddMinutes(30)] : [Anchor.AddMinutes(30)],
            generation.Staged
        );
    }

    [Fact]
    public void Coalesce_OverSeveralBoundedCalls_StagesNothingUntilItsFrozenWindowIsExamined()
    {
        var generation = new Generation(
            new IntervalRecurrenceCalendar("one-minute-v1", Anchor, TimeSpan.FromMinutes(1)),
            MissedOccurrences.Coalesce
        );
        Assert.Equal(new(0, 3, true), generation.Plan(Anchor.AddMinutes(12), 3));
        Assert.Equal(new(0, 3, true), generation.Plan(Anchor.AddMinutes(20), 3));
        Assert.Equal(new(0, 3, true), generation.Plan(Anchor.AddMinutes(20), 3));
        Assert.Empty(generation.Staged);
        Assert.Equal(new(1, 3, true), generation.Plan(Anchor.AddMinutes(20), 3));
        Assert.Equal([Anchor.AddMinutes(12)], generation.Staged);
        Assert.Equal(new(0, 3, true), generation.Plan(Anchor.AddMinutes(20), 3));
        Assert.Equal(new(0, 3, true), generation.Plan(Anchor.AddMinutes(20), 3));
        Assert.Equal(new(2, 2, false), generation.Plan(Anchor.AddMinutes(20), 3));
        Assert.Equal(
            [Anchor.AddMinutes(12), Anchor.AddMinutes(20), Anchor.AddMinutes(21)],
            generation.Staged
        );
    }

    [Fact]
    public void Planning_AtTheFirstOccurrenceExactly_TreatsItAsElapsed()
    {
        var skip = Interval(MissedOccurrences.Skip);
        Assert.Equal(new(1, 0, false), skip.Plan(Anchor.AddMinutes(5)));
        Assert.Equal([Anchor.AddMinutes(10)], skip.Staged);
        var coalesce = Interval(MissedOccurrences.Coalesce);
        Assert.Equal(new(2, 1, false), coalesce.Plan(Anchor.AddMinutes(5)));
        Assert.Equal([Anchor.AddMinutes(5), Anchor.AddMinutes(10)], coalesce.Staged);
    }

    [Fact]
    public void CatchUp_AtEitherBound_LeavesTheRestToTheNextCall()
    {
        var examined = Interval(MissedOccurrences.CatchUp(10));
        Assert.Equal(new(1, 1, true), examined.Plan(Anchor.AddMinutes(10), 1));
        Assert.Equal([Anchor.AddMinutes(5)], examined.Staged);
        var staged = Interval(MissedOccurrences.CatchUp(2));
        Assert.Equal(new(2, 2, true), staged.Plan(Anchor.AddMinutes(10)));
        Assert.Equal([Anchor.AddMinutes(5), Anchor.AddMinutes(10)], staged.Staged);
    }

    [Theory]
    [InlineData("America/New_York", "30 2 * * *", "2026-03-08T00:00:00Z", "2026-03-08T07:00:00Z")]
    [InlineData("Europe/Kyiv", "30 3 * * *", "2026-03-29T00:00:00Z", "2026-03-29T01:00:00Z")]
    public void CoalescedOccurrence_InASpringForwardGap_IsDueAtTheFirstInstantAfterTheGap(
        string zone,
        string expression,
        string anchor,
        string expected
    )
    {
        var gapEnd = DateTimeOffset.Parse(
            expected,
            System.Globalization.CultureInfo.InvariantCulture
        );
        var generation = new Generation(
            new CronRecurrenceCalendar(
                "spring-v1",
                DateTimeOffset.Parse(anchor, System.Globalization.CultureInfo.InvariantCulture),
                expression,
                RecurrenceCronFormat.FiveFields,
                TimeZoneInfo.FindSystemTimeZoneById(zone),
                "pinned-test-rules"
            ),
            MissedOccurrences.Coalesce
        );

        Assert.Equal(new(2, 1, false), generation.Plan(gapEnd.AddMinutes(30)));
        Assert.Equal(gapEnd, generation.Staged[0]);
    }

    // dotnet/runtime#137673: .NET 11 refuses at midnight of 1 January 2038; a fixed runtime advances.
    [Fact]
    public void MidnightCronSchedule_PlannedAcross1January2038_KeepsReadableProgress()
    {
        // Midnight of 31 December 2037 in Sydney, at UTC+11.
        var first = new DateTimeOffset(2037, 12, 30, 13, 0, 0, TimeSpan.Zero);
        var generation = new Generation(
            new CronRecurrenceCalendar(
                "nightly-v1",
                first.AddHours(-1),
                "0 0 * * *",
                RecurrenceCronFormat.FiveFields,
                TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney"),
                "pinned-test-rules"
            ),
            MissedOccurrences.CatchUp(2)
        );

        for (var day = -1; day < 3; day++)
        {
            var refusal = Record.Exception(() => generation.Plan(first.AddDays(day)));
            Assert.True(refusal is null or InvalidOperationException, refusal?.ToString());
        }

        RecurrenceCursor.Read(generation.Progress);
        Assert.NotEmpty(generation.Staged);
        Assert.Equal(
            Enumerable.Range(0, generation.Staged.Count).Select(day => first.AddDays(day)),
            generation.Staged
        );
    }

    // Fails once the runtime repairs dotnet/runtime#137673. Then delete the paragraph of
    // docs/recurrence.md, under "Calendars", that starts "On .NET 11, `TimeZoneInfo` is wrong",
    // this test and the midnight test above. The repair is in .NET 12 (dotnet/runtime#137784). If a
    // .NET 11 servicing release takes it, the paragraph names that release instead of being deleted.
    [Fact]
    public void RuntimeOffset_InSydneyAsLocalYear2038Begins_IsStandardTimeInsteadOfDaylightTime()
    {
        Assert.SkipUnless(
            OperatingSystem.IsLinux(),
            "The fault is shown with Linux's zone files; CI runs this test on Linux."
        );
        var sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

        // Local midnight of 1 January 2038, from where the runtime is wrong until UTC midnight.
        var probe = new DateTimeOffset(2037, 12, 31, 13, 0, 0, TimeSpan.Zero);
        var daylight = TimeSpan.FromHours(11);

        // Zone data that ends its list of transitions in another year, or puts Sydney at another
        // offset around these hours, would say nothing about the runtime.
        Assert.True(
            sydney.GetAdjustmentRules()[^1].DateStart.Year == 2037
                && sydney.GetUtcOffset(probe.AddMinutes(-1)) == daylight
                && sydney.GetUtcOffset(probe.AddHours(11)) == daylight,
            "This host's zone data for Australia/Sydney doesn't fit this test, which needs "
                + "transitions listed up to 2037 and daylight time over the new year of 2038. Run it "
                + "with full, unchanged zone files."
        );

        var offset = sydney.GetUtcOffset(probe);

        Assert.True(
            offset != daylight,
            "The runtime no longer has the fault of dotnet/runtime#137673. Delete the paragraph of "
                + "src/Gloaming.Messaging/docs/recurrence.md that starts \"On .NET 11, `TimeZoneInfo` "
                + "is wrong\", this test and MidnightCronSchedule_PlannedAcross1January2038_"
                + "KeepsReadableProgress. If a .NET 11 servicing release brought the repair, keep the "
                + "paragraph and name that release in it."
        );
        Assert.True(
            offset == TimeSpan.FromHours(10),
            $"Australia/Sydney is at {offset} at {probe:u}: neither the fault of "
                + "dotnet/runtime#137673 (10:00:00) nor the right offset (11:00:00)."
        );
    }

    // A consumer's calendar can fail to advance. Progress built from such an answer is unreadable
    // or keeps a scan in place, so each place that asks refuses it.
    [Theory]
    [InlineData("skip", 5)]
    [InlineData("coalesce", 5)]
    [InlineData("catch up", 5)]
    [InlineData("catch up", 0)]
    public void Planning_WithACalendarThatAnswersTheInstantGiven_IsRefusedWithoutProgress(
        string policy,
        int observedMinutes
    )
    {
        var generation = new Generation(
            new StuckCalendar(Anchor.AddMinutes(5)),
            policy switch
            {
                "skip" => MissedOccurrences.Skip,
                "coalesce" => MissedOccurrences.Coalesce,
                _ => MissedOccurrences.CatchUp(2),
            }
        );
        string progress = generation.Progress;

        Assert.Throws<InvalidOperationException>(() =>
            generation.Plan(Anchor.AddMinutes(observedMinutes))
        );
        Assert.Equal(progress, generation.Progress);
        Assert.Empty(generation.Staged);
    }

    [Fact]
    public void Registration_WithACalendarThatAnswersTheInstantGiven_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            RecurrencePlanner.Start(new StuckCalendar(DateTimeOffset.MinValue))
        );

    // The reader refuses an offset and a fraction of a microsecond, so neither may be stored.
    [Theory]
    [InlineData("2026-11-04T00:05:00Z", "2026-11-04T01:10:00+01:00")]
    [InlineData("2026-11-04T00:05:00Z", "2026-11-04T00:10:00.0000001Z")]
    // The first answer is the one registration stores.
    [InlineData("2026-11-04T01:05:00+01:00", "2026-11-04T00:10:00Z")]
    public void CalendarAnswer_NotUtcAtWholeMicroseconds_IsRefused(string first, string second)
    {
        var calendar = new TwoAnswerCalendar(
            DateTimeOffset.Parse(first, System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(second, System.Globalization.CultureInfo.InvariantCulture)
        );

        Assert.Throws<InvalidOperationException>(() =>
            new Generation(calendar, MissedOccurrences.Skip).Plan(Anchor)
        );
    }

    [Fact]
    public void Planning_AtAnEarlierTimeThanTheLastObservation_ChangesNoProgress()
    {
        var generation = Interval(MissedOccurrences.Skip);
        generation.Plan(Anchor);
        string progress = generation.Progress;

        Assert.Equal(new(0, 0, false), generation.Plan(Anchor.AddTicks(-10)));
        Assert.Equal(progress, generation.Progress);
    }

    [Fact]
    public void CatchUp_ResumedAtAnEarlierTime_ContinuesThroughTheRetainedObservation()
    {
        var generation = Interval(MissedOccurrences.CatchUp(2));
        Assert.Equal(new(2, 2, true), generation.Plan(Anchor.AddMinutes(25)));
        Assert.Equal(new(2, 2, true), generation.Plan(Anchor.AddMinutes(1)));
        Assert.Equal(
            Enumerable.Range(1, 4).Select(index => Anchor.AddMinutes(index * 5)),
            generation.Staged
        );
    }

    [Fact]
    public void Planning_BeforeTheAnchor_StagesTheFirstIntervalAfterTheAnchor()
    {
        var generation = Interval(MissedOccurrences.CatchUp(2));
        Assert.Equal(new(1, 0, false), generation.Plan(Anchor.AddMinutes(-12)));
        Assert.Equal(new(0, 0, false), generation.Plan(Anchor));
        Assert.Equal([Anchor.AddMinutes(5)], generation.Staged);
    }

    [Fact]
    public void IntervalRecurrence_PastTheLastRepresentableInstant_StagesNothingMore()
    {
        var anchor = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var generation = new Generation(
            new IntervalRecurrenceCalendar("last-v1", anchor, TimeSpan.FromHours(16)),
            MissedOccurrences.CatchUp(2)
        );
        Assert.Equal(new(1, 0, false), generation.Plan(anchor));
        Assert.Equal(new(0, 0, false), generation.Plan(anchor.AddHours(23)));
        Assert.Equal([anchor.AddHours(16)], generation.Staged);
    }

    // Stored progress is read back by these names, so renaming a member must not change them.
    [Fact]
    public void Progress_OfAGeneration_IsWrittenUnderTheFixedNames() =>
        Assert.Equal(
            """{"Protocol":1,"Next":"2026-11-04T00:05:00+00:00","Armed":"2026-11-04T00:01:00+00:00","Observed":"2026-11-04T00:04:00+00:00","Window":"2026-11-04T00:03:00+00:00","Candidate":"2026-11-04T00:02:00+00:00"}""",
            new RecurrenceCursor(
                Protocol: 1,
                Next: Anchor.AddMinutes(5),
                Armed: Anchor.AddMinutes(1),
                Observed: Anchor.AddMinutes(4),
                Window: Anchor.AddMinutes(3),
                Candidate: Anchor.AddMinutes(2)
            ).Write()
        );

    // Direct SQL can retain progress that planning cannot rebuild.
    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("""{"Protocol":2}""")]
    [InlineData("""{"Protocol":1,"Observed":"2026-11-04T01:10:00+01:00"}""")]
    [InlineData("""{"Protocol":1,"Candidate":"2026-11-04T00:05:00+00:00"}""")]
    public void RetainedProgress_ThatIsUnreadableOrInconsistent_IsRejectedAsCorrupt(
        string progress
    ) => Assert.Throws<InvalidDataException>(() => RecurrenceCursor.Read(progress));

    [Theory]
    [InlineData("scheduleId")]
    [InlineData("generationId")]
    public void RecurringIntentKey_WithAnEmptyIdentity_IsRejectedNamingTheArgument(string empty)
    {
        var refusal = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RecurringIntentKey(
                "maintenance",
                empty == "scheduleId" ? Guid.Empty : Guid.NewGuid(),
                empty == "generationId" ? Guid.Empty : Guid.NewGuid()
            )
        );

        Assert.Equal(empty, refusal.ParamName);
    }

    // Stored occurrences and progress refer to these, so a release must not change them.
    [Fact]
    public void Occurrence_OfOneGenerationAndDueInstant_KeepsItsDerivedIdentities()
    {
        var key = new RecurringIntentKey(
            "maintenance",
            Guid.Parse("00000000-0000-0000-0000-000000000051"),
            Guid.Parse("00000000-0000-0000-0000-000000000052")
        );

        var occurrence = key.Occurrence(Anchor.AddMinutes(5));

        Assert.Equal(Guid.Parse("d9e36c33-cdad-76b7-c7dc-27b1af089f87"), occurrence.MessageId);
        Assert.Equal(Guid.Parse("a8c130de-fc40-fc6b-1971-075f23057b7d"), occurrence.OccurrenceId);
        Assert.Equal(Guid.Parse("22409c99-f391-4b7f-97fb-c3fd557bc02a"), key.Schedule);
    }

    private static Generation Interval(MissedOccurrences missed) =>
        new(new IntervalRecurrenceCalendar("rotation-v1", Anchor, TimeSpan.FromMinutes(5)), missed);

    // Has one occurrence and then answers with the instant it was given.
    private sealed class StuckCalendar(DateTimeOffset first) : IRecurrenceCalendar
    {
        public string Descriptor => "stuck";

        public DateTimeOffset? NextAfter(DateTimeOffset after) => after < first ? first : after;
    }

    // Answers with its first occurrence up to it, and with the second from then on.
    private sealed class TwoAnswerCalendar(DateTimeOffset first, DateTimeOffset second)
        : IRecurrenceCalendar
    {
        public string Descriptor => "two-answers";

        public DateTimeOffset? NextAfter(DateTimeOffset after) => after < first ? first : second;
    }

    private sealed class Generation(IRecurrenceCalendar calendar, MissedOccurrences missed)
    {
        public string Progress { get; private set; } = RecurrencePlanner.Start(calendar).Write();

        public List<DateTimeOffset> Staged { get; } = [];

        public RecurrencePlan Plan(DateTimeOffset observedAt, int maxExamined = 100)
        {
            var advance = RecurrencePlanner.Advance(
                RecurrenceCursor.Read(Progress),
                calendar,
                missed,
                observedAt,
                maxExamined,
                TestContext.Current.CancellationToken
            );
            Progress = advance.Cursor.Write();
            Staged.AddRange(advance.Due);
            return new(advance.Due.Count, advance.Examined, advance.MoreWork);
        }
    }
}
