using System.Text.Json;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

// How far one generation is planned. Next is the first occurrence not yet decided, Armed the staged
// future one, and Observed the latest instant planned at. While Coalesce scans, Window is its cutoff
// and Candidate the latest occurrence found so far.
internal sealed record RecurrenceCursor(
    int Protocol,
    DateTimeOffset? Next,
    DateTimeOffset? Armed,
    DateTimeOffset? Observed,
    DateTimeOffset? Window,
    DateTimeOffset? Candidate
)
{
    internal string Write() => JsonSerializer.Serialize(this);

    // Every rebuild failure of the retained progress is InvalidDataException; the decoder's or
    // the instant check's own error stays available as the inner exception.
    internal static RecurrenceCursor Read(string progress)
    {
        RecurrenceCursor? cursor;
        try
        {
            cursor = JsonSerializer.Deserialize<RecurrenceCursor>(progress);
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
