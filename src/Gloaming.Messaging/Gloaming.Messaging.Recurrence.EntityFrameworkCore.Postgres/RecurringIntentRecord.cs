using System.Text.Json;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

// The stored values of one generation. Definition is compared as exact text; Progress is the
// planner's versioned cursor.
internal sealed record RecurringIntentRecord(
    string Definition,
    string Progress,
    RecurringIntentState State
)
{
    internal static RecurringIntentRecord From(RecurrenceDefinition definition) =>
        new(
            definition.Descriptor,
            Write(new(1, definition.Next(definition.Anchor), null, null, null, null)),
            RecurringIntentState.Active
        );

    internal static string Write(RecurrenceCursor cursor) => JsonSerializer.Serialize(cursor);

    // Every rebuild failure of the retained progress is InvalidDataException; the decoder's or
    // the instant check's own error stays available as the inner exception.
    internal RecurrenceCursor Cursor()
    {
        RecurrenceCursor? cursor;
        try
        {
            cursor = JsonSerializer.Deserialize<RecurrenceCursor>(Progress);
            if (cursor?.Protocol != 1)
                throw new InvalidDataException(
                    "Unsupported or invalid retained recurrence progress."
                );

            foreach (
                var instant in new[]
                {
                    cursor.Next,
                    cursor.Armed,
                    cursor.Observed,
                    cursor.Window,
                    cursor.Candidate,
                }
            )
                if (instant is { } value)
                    RecurrenceDefinition.RequireInstant(value);
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw new InvalidDataException(
                "Unsupported or invalid retained recurrence progress.",
                error
            );
        }

        if (
            cursor.Window is null && cursor.Candidate is not null
            || cursor.Window is { } cutoff
                && (
                    cursor.Observed is null || cutoff > cursor.Observed || cursor.Candidate > cutoff
                )
            || cursor.Armed is { } armed
                && (cursor.Next is { } next && next <= armed || cursor.Window is not null)
        )
            throw new InvalidDataException("Inconsistent retained recurrence progress.");

        return cursor;
    }
}

internal sealed record RecurrenceCursor(
    int Protocol,
    DateTimeOffset? Next,
    DateTimeOffset? Armed,
    DateTimeOffset? Observed,
    DateTimeOffset? Window,
    DateTimeOffset? Candidate
);
