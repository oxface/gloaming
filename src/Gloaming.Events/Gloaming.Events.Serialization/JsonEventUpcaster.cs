using System.Text.Json;

namespace Gloaming.Events.Serialization;

/// <summary>Converts the payload of one event name from a schema version to a later one.</summary>
public abstract class JsonEventUpcaster
{
    /// <summary>Declares the event name and the two schema versions that the upcaster converts
    /// between.</summary>
    /// <param name="eventName">The stored event name.</param>
    /// <param name="fromSchemaVersion">The schema version of the payload to convert, at least
    /// 1.</param>
    /// <param name="toSchemaVersion">The later schema version that the upcaster produces.</param>
    /// <exception cref="ArgumentException">The event name is blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The source version is less than 1, or the
    /// target version is not later than it.</exception>
    protected JsonEventUpcaster(string eventName, int fromSchemaVersion, int toSchemaVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentOutOfRangeException.ThrowIfLessThan(fromSchemaVersion, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(toSchemaVersion, fromSchemaVersion);

        EventName = eventName;
        FromSchemaVersion = fromSchemaVersion;
        ToSchemaVersion = toSchemaVersion;
    }

    /// <summary>The stored event name that the upcaster applies to.</summary>
    public string EventName { get; }

    /// <summary>The schema version of the payload to convert.</summary>
    public int FromSchemaVersion { get; }

    /// <summary>The later schema version that the upcaster produces.</summary>
    public int ToSchemaVersion { get; }

    /// <summary>Creates an upcaster that returns the payload unchanged, for a later version that
    /// can read the older JSON.</summary>
    /// <remarks>The codec's serializer options decide what a member that the older payload lacks
    /// becomes.</remarks>
    /// <param name="eventName">The stored event name.</param>
    /// <param name="fromSchemaVersion">The older schema version, at least 1.</param>
    /// <param name="toSchemaVersion">The later schema version.</param>
    /// <returns>The upcaster.</returns>
    /// <exception cref="ArgumentException">The event name is blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The source version is less than 1, or the
    /// target version is not later than it.</exception>
    public static JsonEventUpcaster PassThrough(
        string eventName,
        int fromSchemaVersion,
        int toSchemaVersion
    ) => new IdentityUpcaster(eventName, fromSchemaVersion, toSchemaVersion);

    /// <summary>Returns the payload converted to the later schema version.</summary>
    /// <remarks>An implementation is pure and thread-safe, and returns an element that is neither
    /// undefined nor JSON null and whose document is not disposed.
    /// <see cref="JsonEventCodec{TEvent}.Deserialize"/> reports a
    /// <see cref="KeyNotFoundException"/>, <see cref="FormatException"/>,
    /// <see cref="JsonException"/> or <see cref="InvalidOperationException"/> from it as
    /// <see cref="EventDecodingFailure.InvalidPayload"/>, except an
    /// <see cref="ObjectDisposedException"/>.</remarks>
    /// <param name="payload">The payload of the earlier schema version.</param>
    /// <returns>The payload of the later schema version.</returns>
    public abstract JsonElement Upcast(JsonElement payload);

    private sealed class IdentityUpcaster(string eventName, int fromVersion, int toVersion)
        : JsonEventUpcaster(eventName, fromVersion, toVersion)
    {
        public override JsonElement Upcast(JsonElement payload) => payload;
    }
}
