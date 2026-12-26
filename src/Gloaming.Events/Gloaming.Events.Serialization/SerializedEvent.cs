using System.Text.Json;

namespace Gloaming.Events.Serialization;

/// <summary>An encoded event: its stored name, schema version and JSON payload.</summary>
/// <param name="EventName">The registered event name.</param>
/// <param name="SchemaVersion">The registered schema version of <paramref name="Payload"/>.</param>
/// <param name="Payload">The event as JSON.</param>
public sealed record SerializedEvent(string EventName, int SchemaVersion, JsonElement Payload)
{
    /// <summary>Names the event without its payload.</summary>
    /// <returns>The event name and schema version.</returns>
    public override string ToString() =>
        $"{nameof(SerializedEvent)} {{ {nameof(EventName)} = {EventName}, {nameof(SchemaVersion)} = {SchemaVersion} }}";
}
