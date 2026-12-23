namespace Gloaming.Messaging;

// Decides one planning call from the retained progress alone: no clock, database or identity.
internal static class RecurrencePlanner
{
    // The calendar holds its own anchor, so its first occurrence follows any earlier instant.
    internal static RecurrenceCursor Start(IRecurrenceCalendar calendar) =>
        new(1, Following(calendar, DateTimeOffset.MinValue), null, null, null, null);

    internal static RecurrenceAdvance Advance(
        RecurrenceCursor cursor,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        DateTimeOffset observedAt,
        int maximumExamined,
        CancellationToken cancellationToken
    )
    {
        // Decisions depend only on the highest observation, so a trailing clock plans at the
        // retained one and never moves it back.
        if (cursor.Observed is { } previous && previous > observedAt)
            observedAt = previous;

        cursor = cursor with { Observed = observedAt };
        // Repeated early calls keep the armed occurrence instead of walking into the future.
        if (cursor.Armed > observedAt)
            return new(cursor, [], 0);

        cursor = cursor with { Armed = null };
        var elapsed = missed.Policy switch
        {
            MissedOccurrencePolicy.Skip => Skip(cursor, calendar, observedAt),
            MissedOccurrencePolicy.Coalesce => Coalesce(
                cursor,
                calendar,
                observedAt,
                maximumExamined,
                cancellationToken
            ),
            _ => CatchUp(cursor, calendar, missed, observedAt, maximumExamined, cancellationToken),
        };
        return ArmNext(elapsed, calendar, missed, observedAt);
    }

    private static RecurrenceAdvance Skip(
        RecurrenceCursor cursor,
        IRecurrenceCalendar calendar,
        DateTimeOffset observedAt
    ) =>
        new(
            cursor.Next <= observedAt
                ? cursor with
                {
                    Next = Following(calendar, observedAt),
                }
                : cursor,
            [],
            0
        );

    // The cutoff stays frozen until the scan reaches it, so a later observation cannot extend a
    // window that is still open.
    private static RecurrenceAdvance Coalesce(
        RecurrenceCursor cursor,
        IRecurrenceCalendar calendar,
        DateTimeOffset observedAt,
        int maximumExamined,
        CancellationToken cancellationToken
    )
    {
        if (cursor.Window is null && cursor.Next <= observedAt)
            cursor = cursor with { Window = observedAt };

        if (cursor.Window is not { } cutoff)
            return new(cursor, [], 0);

        int examined = 0;
        while (cursor.Next is { } next && next <= cutoff)
        {
            if (examined == maximumExamined)
                return new(cursor, [], examined);

            cancellationToken.ThrowIfCancellationRequested();
            examined++;
            cursor = cursor with { Candidate = next, Next = Following(calendar, next) };
        }

        return new(
            cursor with
            {
                Window = null,
                Candidate = null,
            },
            cursor.Candidate is { } latest ? [latest] : [],
            examined
        );
    }

    private static RecurrenceAdvance CatchUp(
        RecurrenceCursor cursor,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        DateTimeOffset observedAt,
        int maximumExamined,
        CancellationToken cancellationToken
    )
    {
        List<DateTimeOffset> due = [];
        while (
            cursor.Next is { } next
            && next <= observedAt
            && missed.Admits(due.Count)
            && due.Count < maximumExamined
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            due.Add(next);
            cursor = cursor with { Next = Following(calendar, next) };
        }

        return new(cursor, due, due.Count);
    }

    // One future occurrence is armed, once no elapsed one is left and the policy's bound allows it.
    private static RecurrenceAdvance ArmNext(
        RecurrenceAdvance elapsed,
        IRecurrenceCalendar calendar,
        MissedOccurrences missed,
        DateTimeOffset observedAt
    )
    {
        var cursor = elapsed.Cursor;
        if (
            cursor.Window is not null
            || cursor.Next is not { } future
            || future <= observedAt
            || !missed.Admits(elapsed.Due.Count)
        )
            return elapsed;

        return elapsed with
        {
            Cursor = cursor with { Armed = future, Next = Following(calendar, future) },
            Due = [.. elapsed.Due, future],
        };
    }

    // Refuses, before it is stored, an answer the reader of the progress would refuse: one not after
    // the instant asked about, which would also keep a scan where it is, or one not in UTC at whole
    // microseconds.
    private static DateTimeOffset? Following(IRecurrenceCalendar calendar, DateTimeOffset instant)
    {
        var next = calendar.NextAfter(instant);
        if (next <= instant)
            throw new InvalidOperationException(
                $"The recurrence calendar {calendar.GetType().FullName} cannot advance: asked for the occurrence after {instant:O}, it answered {next:O}."
            );

        if (
            next is { } answer
            && (answer.Offset != TimeSpan.Zero || answer.Ticks % TimeSpan.TicksPerMicrosecond != 0)
        )
            throw new InvalidOperationException(
                $"The recurrence calendar {calendar.GetType().FullName} must answer in UTC at whole microseconds, not {answer:O}."
            );

        return next;
    }
}
