namespace Gloaming.Messaging;

// What one planning call decides: the progress to store, the occurrences to stage in order, and
// the elapsed ones it stepped through.
internal sealed record RecurrenceAdvance(
    RecurrenceCursor Cursor,
    IReadOnlyList<DateTimeOffset> Due,
    int Examined
)
{
    internal bool MoreWork =>
        Cursor.Window is not null || Cursor.Armed is null && Cursor.Next is not null;
}
