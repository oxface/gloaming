namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

// Decides one planning call from the retained progress alone: no clock, database or identity.
internal static class RecurrencePlanner
{
    internal static RecurrenceCursor Start(RecurrenceDefinition definition) =>
        new(1, definition.Next(definition.Anchor), null, null, null, null);

    internal static RecurrenceAdvance Advance(
        RecurrenceCursor cursor,
        RecurrenceDefinition definition,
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
        var elapsed = definition.Missed.Policy switch
        {
            MissedOccurrencePolicy.Skip => Skip(cursor, definition, observedAt),
            MissedOccurrencePolicy.Coalesce => Coalesce(
                cursor,
                definition,
                observedAt,
                maximumExamined,
                cancellationToken
            ),
            _ => CatchUp(cursor, definition, observedAt, maximumExamined, cancellationToken),
        };
        return ArmNext(elapsed, definition, observedAt);
    }

    private static RecurrenceAdvance Skip(
        RecurrenceCursor cursor,
        RecurrenceDefinition definition,
        DateTimeOffset observedAt
    ) =>
        new(
            cursor.Next <= observedAt ? cursor with { Next = definition.Next(observedAt) } : cursor,
            [],
            0
        );

    // The cutoff stays frozen until the scan reaches it, so a later observation cannot extend a
    // window that is still open.
    private static RecurrenceAdvance Coalesce(
        RecurrenceCursor cursor,
        RecurrenceDefinition definition,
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
            cursor = cursor with { Candidate = next, Next = definition.Next(next) };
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
        RecurrenceDefinition definition,
        DateTimeOffset observedAt,
        int maximumExamined,
        CancellationToken cancellationToken
    )
    {
        List<DateTimeOffset> due = [];
        while (
            cursor.Next is { } next
            && next <= observedAt
            && definition.Missed.Admits(due.Count)
            && due.Count < maximumExamined
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            due.Add(next);
            cursor = cursor with { Next = definition.Next(next) };
        }

        return new(cursor, due, due.Count);
    }

    // One future occurrence is armed, once no elapsed one is left and the policy's bound allows it.
    private static RecurrenceAdvance ArmNext(
        RecurrenceAdvance elapsed,
        RecurrenceDefinition definition,
        DateTimeOffset observedAt
    )
    {
        var cursor = elapsed.Cursor;
        if (
            cursor.Window is not null
            || cursor.Next is not { } future
            || future <= observedAt
            || !definition.Missed.Admits(elapsed.Due.Count)
        )
            return elapsed;

        return elapsed with
        {
            Cursor = cursor with { Armed = future, Next = definition.Next(future) },
            Due = [.. elapsed.Due, future],
        };
    }
}
