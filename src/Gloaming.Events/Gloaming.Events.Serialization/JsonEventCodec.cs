using System.Text.Json;

namespace Gloaming.Events.Serialization;

/// <summary>Converts registered event types to and from JSON by their stored name and schema
/// version.</summary>
/// <typeparam name="TEvent">The type that the events share.</typeparam>
public sealed class JsonEventCodec<TEvent>
    where TEvent : class
{
    private readonly Dictionary<Type, EventRegistration<TEvent>> _byType = [];
    private readonly Dictionary<(string Name, int Version), Type> _byIdentity = [];
    private readonly Dictionary<(string Name, int Version), DecodePath> _upcastPaths = [];
    private readonly JsonSerializerOptions _options;

    /// <summary>Builds a codec from serializer options, event registrations and
    /// upcasters.</summary>
    /// <remarks>The options are copied and the copy is made read-only. Each upcaster's source
    /// version must lead through later versions to a registration.</remarks>
    /// <param name="options">The serializer options for every payload.</param>
    /// <param name="registrations">One registration for each event type that the codec
    /// writes.</param>
    /// <param name="upcasters">The upcasters for older schema versions, or null for none.</param>
    /// <exception cref="ArgumentException">An event type or a name and version is registered twice,
    /// two upcasters or an upcaster and a registration have the same source, or an upcaster's path
    /// ends at no registration.</exception>
    public JsonEventCodec(
        JsonSerializerOptions options,
        IEnumerable<EventRegistration<TEvent>> registrations,
        IEnumerable<JsonEventUpcaster>? upcasters = null
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registrations);

        foreach (EventRegistration<TEvent> registration in registrations)
        {
            ArgumentNullException.ThrowIfNull(registration);

            if (!_byType.TryAdd(registration.EventType, registration))
                throw new ArgumentException(
                    "An event CLR type has more than one write registration.",
                    nameof(registrations)
                );
            if (
                !_byIdentity.TryAdd(
                    (registration.EventName, registration.SchemaVersion),
                    registration.EventType
                )
            )
                throw new ArgumentException(
                    "A durable event name/version has more than one registration.",
                    nameof(registrations)
                );
        }

        ConfigureUpcasting(upcasters ?? []);
        _options = new JsonSerializerOptions(options);
        _options.MakeReadOnly(populateMissingResolver: true);
    }

    /// <summary>Encodes an event under the name and schema version registered for its exact runtime
    /// type.</summary>
    /// <param name="eventData">The event.</param>
    /// <returns>The stored name, schema version and payload.</returns>
    /// <exception cref="InvalidOperationException">The event's runtime type is not
    /// registered.</exception>
    /// <exception cref="JsonException"><c>System.Text.Json</c> cannot write the event, as when its
    /// object graph has a cycle.</exception>
    /// <exception cref="NotSupportedException"><c>System.Text.Json</c> does not support a type that
    /// the event holds.</exception>
    public SerializedEvent Serialize(TEvent eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        Type type = eventData.GetType();
        if (!_byType.TryGetValue(type, out var registration))
            throw new InvalidOperationException("The event runtime type is not registered.");

        return new SerializedEvent(
            registration.EventName,
            registration.SchemaVersion,
            JsonSerializer.SerializeToElement(eventData, type, _options)
        );
    }

    /// <summary>Decodes a stored payload, upcasting it first when its schema version has an
    /// upcaster.</summary>
    /// <remarks>The stored payload is not rewritten.</remarks>
    /// <param name="eventName">The stored event name.</param>
    /// <param name="schemaVersion">The stored schema version.</param>
    /// <param name="payload">The stored payload.</param>
    /// <returns>The event, of the registered type.</returns>
    /// <exception cref="EventDecodingException">No registration or upcaster has the name and
    /// version (<see cref="EventDecodingFailure.UnknownEvent"/>), or the payload cannot be upcast
    /// or deserialized (<see cref="EventDecodingFailure.InvalidPayload"/>).</exception>
    /// <exception cref="NotSupportedException"><c>System.Text.Json</c> cannot construct the
    /// registered type.</exception>
    public TEvent Deserialize(string eventName, int schemaVersion, JsonElement payload)
    {
        ArgumentNullException.ThrowIfNull(eventName);

        var identity = (eventName, schemaVersion);
        _upcastPaths.TryGetValue(identity, out DecodePath? path);
        if (!_byIdentity.TryGetValue(identity, out Type? type) && path is null)
            throw new EventDecodingException(
                eventName,
                schemaVersion,
                EventDecodingFailure.UnknownEvent
            );
        if (payload.ValueKind == JsonValueKind.Undefined)
            throw new EventDecodingException(
                eventName,
                schemaVersion,
                EventDecodingFailure.InvalidPayload
            );

        try
        {
            if (path is not null)
            {
                // Clone, so that no step's document has to stay alive and the caller's element
                // stays untouched.
                ValidateUpcastPayload(payload, eventName, schemaVersion);

                payload = payload.Clone();
                foreach (JsonEventUpcaster step in path.Steps)
                {
                    payload = Upcast(step, payload, eventName, schemaVersion);
                    ValidateUpcastPayload(payload, eventName, schemaVersion);

                    payload = payload.Clone();
                }

                type = path.EventType;
            }

            return (TEvent?)payload.Deserialize(type!, _options)
                ?? throw new EventDecodingException(
                    eventName,
                    schemaVersion,
                    EventDecodingFailure.InvalidPayload
                );
        }
        catch (JsonException exception)
        {
            throw new EventDecodingException(
                eventName,
                schemaVersion,
                EventDecodingFailure.InvalidPayload,
                exception
            );
        }
    }

    // JsonElement accessors report a stored payload of the wrong shape with these exceptions, so
    // an upcaster written with GetProperty or GetInt32 classifies bad stored data like the codec.
    // A disposed element is a programming error and still propagates.
    private static JsonElement Upcast(
        JsonEventUpcaster step,
        JsonElement payload,
        string eventName,
        int schemaVersion
    )
    {
        try
        {
            return step.Upcast(payload);
        }
        catch (Exception exception)
            when (exception
                    is KeyNotFoundException
                        or FormatException
                        or InvalidOperationException
                        and not ObjectDisposedException
            )
        {
            throw new EventDecodingException(
                eventName,
                schemaVersion,
                EventDecodingFailure.InvalidPayload,
                exception
            );
        }
    }

    private void ConfigureUpcasting(IEnumerable<JsonEventUpcaster> upcasters)
    {
        Dictionary<(string Name, int Version), JsonEventUpcaster> steps = [];
        foreach (JsonEventUpcaster step in upcasters)
        {
            ArgumentNullException.ThrowIfNull(step);

            var source = (step.EventName, step.FromSchemaVersion);
            if (_byIdentity.ContainsKey(source) || !steps.TryAdd(source, step))
                throw new ArgumentException(
                    "An upcaster source has more than one interpretation.",
                    nameof(upcasters)
                );
        }

        // A unique, strictly increasing path must end at an explicit CLR registration.
        // Resolve once during construction; decoding never guesses a nearest schema.
        foreach (var source in steps.Keys)
        {
            List<JsonEventUpcaster> path = [];
            var current = source;
            while (!_byIdentity.ContainsKey(current))
            {
                if (!steps.TryGetValue(current, out JsonEventUpcaster? step))
                    throw new ArgumentException(
                        "An upcaster path does not reach a registered event schema.",
                        nameof(upcasters)
                    );

                path.Add(step);
                current = (step.EventName, step.ToSchemaVersion);
            }

            _upcastPaths.Add(source, new DecodePath(_byIdentity[current], path.ToArray()));
        }
    }

    private static void ValidateUpcastPayload(
        JsonElement payload,
        string eventName,
        int schemaVersion
    )
    {
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new EventDecodingException(
                eventName,
                schemaVersion,
                EventDecodingFailure.InvalidPayload
            );
    }

    private sealed record DecodePath(Type EventType, JsonEventUpcaster[] Steps);
}
