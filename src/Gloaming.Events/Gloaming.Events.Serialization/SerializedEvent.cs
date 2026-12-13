using System.Text.Json;

namespace Gloaming.Events.Serialization;

/// <summary>Encoded event identity and payload, without stream or transport metadata.</summary>
/// <param name="EventName">The registered durable event name.</param>
/// <param name="SchemaVersion">The registered schema version of <paramref name="Payload"/>.</param>
/// <param name="Payload">The native JSON payload.</param>
public sealed record SerializedEvent(string EventName, int SchemaVersion, JsonElement Payload);
