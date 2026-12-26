using System.Text.Json;

namespace Gloaming.EventSourcing;

/// <summary>One captured source row.</summary>
/// <remarks>Payload names, schemas and the code that reads them are the consumer's.</remarks>
/// <param name="Position">The feed position, which on PostgreSQL the rows of one source transaction
/// share and on SQLite each row has alone.</param>
/// <param name="Source">The name of the captured source.</param>
/// <param name="StreamKey">The complete stream key as a JSON array in configured column order, each
/// value rendered as in the envelope.</param>
/// <param name="Version">The stream version of the captured row.</param>
/// <param name="EventKey">The complete primary key as a JSON array in declared order, each value
/// rendered as in the envelope.</param>
/// <param name="Envelope">The source's declared columns as one JSON object, each value rendered by
/// its <see cref="EventFeedColumnType"/> the same way on every database.</param>
public sealed record FeedEvent(
    long Position,
    string Source,
    JsonElement StreamKey,
    long Version,
    JsonElement EventKey,
    JsonElement Envelope
)
{
    /// <summary>Names the row without its keys or envelope.</summary>
    /// <returns>The feed position, source name and stream version.</returns>
    public override string ToString() =>
        $"{nameof(FeedEvent)} {{ {nameof(Position)} = {Position}, {nameof(Source)} = {Source}, {nameof(Version)} = {Version} }}";
}
