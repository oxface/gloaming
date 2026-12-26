using System.Text.Json;

namespace Gloaming.EventSourcing;

/// <summary>One captured source row; the consumer owns payload names, schemas and readers.</summary>
/// <param name="Position">The retained feed position. On PostgreSQL the rows one source
/// transaction captured share it; on SQLite each row has its own.</param>
/// <param name="Source">The configured source binding name.</param>
/// <param name="StreamKey">The complete stream key as a JSON array in configured column order,
/// each value rendered as in the envelope.</param>
/// <param name="Version">The stream version of the captured row.</param>
/// <param name="EventKey">The complete primary key as a JSON array in declared order, each value
/// rendered as in the envelope.</param>
/// <param name="Envelope">The source's declared columns as one JSON object, each value rendered
/// by its <see cref="EventFeedColumnType"/> the same way on every database.</param>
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
