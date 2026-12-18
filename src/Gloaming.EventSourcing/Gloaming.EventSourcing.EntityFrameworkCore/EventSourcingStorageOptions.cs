using Gloaming.Json;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Consumer-selected table/schema names and payload budget for native stream and stored-event records.</summary>
public sealed record EventSourcingStorageOptions
{
    /// <summary>The consumer-owned table for stream identity and committed version metadata.</summary>
    public string StreamsTable { get; init; } = "event_streams";

    /// <summary>The append-only stored-event envelope table.</summary>
    public string EventsTable { get; init; } = "events";

    /// <summary>The consumer-owned native database schema for these mappings.</summary>
    public string? Schema { get; init; }

    /// <summary>
    /// The most UTF-8 bytes of JSON text an event payload in this table can have, 1 MiB
    /// (<see cref="JsonAdmission.DefaultMaximumBytes"/>) unless set. Appends and the event-stream
    /// save guard refuse a larger payload with <see cref="System.Text.Json.JsonException"/>
    /// (<c>The event payload exceeds &lt;n&gt; bytes of JSON text.</c>): an append refuses it
    /// before it tracks anything, and the guard before EF sends write commands. It must be
    /// positive; otherwise <c>ConfigureEventSourcingStorage</c> throws
    /// <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    public int MaximumPayloadBytes { get; init; } = JsonAdmission.DefaultMaximumBytes;
}
