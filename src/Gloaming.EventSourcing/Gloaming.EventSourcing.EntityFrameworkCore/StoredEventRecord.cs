using System.Text.Json;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>A ready-made event row for streams whose key is <c>StreamId</c> alone.</summary>
/// <remarks>Using it is optional. Map <see cref="Payload"/> to the database's JSON column; encoding
/// and saving stay the consumer's.</remarks>
public sealed class StoredEventRecord : IStoredEventRecord
{
    /// <inheritdoc />
    public Guid EventId { get; set; }

    /// <inheritdoc />
    public Guid StreamId { get; set; }

    /// <inheritdoc />
    public long StreamVersion { get; set; }

    /// <inheritdoc />
    public string EventName { get; set; } = null!;

    /// <inheritdoc />
    public int SchemaVersion { get; set; }

    /// <inheritdoc />
    public DateTimeOffset RecordedAt { get; set; }

    /// <inheritdoc />
    public JsonElement Payload { get; set; }
}
