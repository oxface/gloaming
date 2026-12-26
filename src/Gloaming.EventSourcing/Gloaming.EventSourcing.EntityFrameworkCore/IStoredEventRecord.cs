using System.Text.Json;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The columns of a stored event row.</summary>
/// <remarks>The consumer's
/// <see cref="EventRecordMapping{TEvent, TStreamRecord, TStoredEventRecord}"/> sets the name,
/// schema version and payload; the append sets the ID, stream, version and recorded time.</remarks>
public interface IStoredEventRecord
{
    /// <summary>The event's ID, a version 7 UUID that the append assigns.</summary>
    Guid EventId { get; set; }

    /// <summary>The ID of the event's stream.</summary>
    Guid StreamId { get; set; }

    /// <summary>The event's position in its stream; positions start at 1 and have no
    /// gaps.</summary>
    long StreamVersion { get; set; }

    /// <summary>The stored name of the event's type, at most 200 characters.</summary>
    string EventName { get; set; }

    /// <summary>The version of the payload's schema, at least 1.</summary>
    int SchemaVersion { get; set; }

    /// <summary>The UTC time of the append that added the event, not its commit time.</summary>
    DateTimeOffset RecordedAt { get; set; }

    /// <summary>The event as JSON.</summary>
    /// <remarks>The consumer decodes it.</remarks>
    JsonElement Payload { get; set; }
}
