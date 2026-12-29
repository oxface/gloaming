using System.Diagnostics.CodeAnalysis;

namespace Gloaming.Events.Serialization;

/// <summary>Binds one concrete event type to the name and schema version that it is stored
/// under.</summary>
/// <typeparam name="TEvent">The type that the codec's events share.</typeparam>
public sealed class EventRegistration<TEvent>
    where TEvent : class
{
    private EventRegistration(Type eventType, string eventName, int schemaVersion)
    {
        EventType = eventType;
        EventName = eventName;
        SchemaVersion = schemaVersion;
    }

    internal Type EventType { get; }

    /// <summary>The name that the event is stored under, independent of the CLR type
    /// name.</summary>
    public string EventName { get; }

    /// <summary>The schema version that the event is written with, at least 1.</summary>
    public int SchemaVersion { get; }

    /// <summary>Creates a registration of one concrete event type.</summary>
    /// <typeparam name="TConcrete">The exact runtime type of the events.</typeparam>
    /// <param name="eventName">The name to store the events under.</param>
    /// <param name="schemaVersion">The schema version to write, at least 1.</param>
    /// <returns>The registration.</returns>
    /// <exception cref="ArgumentException">The name is blank, or <typeparamref name="TConcrete"/>
    /// is abstract or an interface.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The schema version is less than 1.</exception>
    [SuppressMessage(
        "Design",
        "CA1000:Do not declare static members on generic types",
        Justification = "The family type scopes registration; the factory selects its concrete event type."
    )]
    public static EventRegistration<TEvent> For<TConcrete>(string eventName, int schemaVersion)
        where TConcrete : class, TEvent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentOutOfRangeException.ThrowIfLessThan(schemaVersion, 1);

        Type type = typeof(TConcrete);
        if (!type.IsClass || type.IsAbstract)
            throw new ArgumentException("Register a concrete reference event type.");

        return new EventRegistration<TEvent>(type, eventName, schemaVersion);
    }
}
