using Gloaming.Json;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The table names, schema and payload limit of the mapped stream header and event
/// rows.</summary>
public sealed record EventSourcingStorageOptions
{
    /// <summary>The table of stream headers.</summary>
    public string StreamsTable { get; init; } = "event_streams";

    /// <summary>The append-only table of stored events.</summary>
    public string EventsTable { get; init; } = "events";

    /// <summary>The database schema of both tables, or null for the context's default.</summary>
    public string? Schema { get; init; }

    /// <summary>The most UTF-8 bytes of JSON text that an event payload in this table can have, 1
    /// MiB (<see cref="JsonAdmission.DefaultMaxBytes"/>) unless set.</summary>
    /// <remarks>
    /// <para>An append refuses a larger payload with <see cref="System.Text.Json.JsonException"/>
    /// before it tracks anything. The value must be positive; otherwise
    /// <c>ConfigureEventSourcingStorage</c> throws
    /// <see cref="ArgumentOutOfRangeException"/>.</para>
    /// <para>Policy: the consumer sets it. A projection over this table needs a feed page byte
    /// limit that covers the largest envelope that the limit admits.</para>
    /// </remarks>
    public int MaxPayloadBytes { get; init; } = JsonAdmission.DefaultMaxBytes;
}
