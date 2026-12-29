namespace Gloaming.EventSourcing;

/// <summary>A base class that keeps an aggregate's state, versions and pending events for the
/// consumer's domain operations.</summary>
/// <typeparam name="TState">The aggregate's state.</typeparam>
/// <typeparam name="TEvent">The type that its events share.</typeparam>
public abstract class EventSourcedAggregate<TState, TEvent> : IEventSourcedAggregate<TEvent>
    where TState : class
    where TEvent : class
{
    private readonly List<TEvent> _pending = [];

    /// <summary>Sets the identity, version and state that the aggregate was loaded with.</summary>
    /// <remarks>It calls neither <see cref="Evolve"/> nor <see cref="ValidateCandidate"/>, and
    /// starts with no pending events.</remarks>
    /// <param name="id">The stream's ID.</param>
    /// <param name="observedVersion">The stream's version, or zero for a stream without
    /// events.</param>
    /// <param name="observedState">The state at that version; null exactly when the version is
    /// zero.</param>
    /// <exception cref="ArgumentOutOfRangeException">The ID is empty or the version is
    /// negative.</exception>
    /// <exception cref="ArgumentException">State is supplied for version zero, or missing for a
    /// later one.</exception>
    protected EventSourcedAggregate(Guid id, long observedVersion, TState? observedState)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(observedVersion);
        if ((observedVersion == 0) != (observedState is null))
            throw new ArgumentException(
                "Supply state exactly for an existing aggregate.",
                nameof(observedState)
            );

        Id = id;
        ExpectedVersion = Version = observedVersion;
        State = observedState;
        PendingEvents = _pending.AsReadOnly();
    }

    /// <summary>The ID of the aggregate and of its stream.</summary>
    public Guid Id { get; }

    /// <summary>The stream version that the aggregate was loaded at, which accepted events do not
    /// advance.</summary>
    public long ExpectedVersion { get; }

    /// <summary>The loaded version plus the number of pending events.</summary>
    public long Version { get; private set; }

    /// <summary>The state at <see cref="Version"/>, or null while the stream has no
    /// event.</summary>
    public TState? State { get; private set; }

    /// <summary>The events accepted since the aggregate was loaded, in order.</summary>
    /// <remarks>Reading them or appending them does not clear them.</remarks>
    public IReadOnlyList<TEvent> PendingEvents { get; }

    /// <summary>Evolves the state with a batch of new events and accepts them when the resulting
    /// state is valid.</summary>
    /// <remarks>An exception from <see cref="Evolve"/> or <see cref="ValidateCandidate"/> leaves
    /// the state, version and pending events as they were. An empty batch changes nothing and calls
    /// neither.</remarks>
    /// <param name="events">The new events, in order.</param>
    /// <exception cref="InvalidOperationException"><see cref="Evolve"/> returned null.</exception>
    protected void ApplyChanges(IReadOnlyList<TEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        TEvent[] batch = events.ToArray();
        foreach (TEvent @event in batch)
            ArgumentNullException.ThrowIfNull(@event);
        if (batch.Length == 0)
            return;

        long nextVersion = checked(Version + batch.Length);
        TState candidate = Evolve(State, batch)
            ?? throw new InvalidOperationException("Evolution must produce a candidate state.");
        ValidateCandidate(candidate);

        _pending.AddRange(batch);
        State = candidate;
        Version = nextVersion;
    }

    /// <summary>Returns the state that results from applying events to a state, without side
    /// effects.</summary>
    /// <param name="state">The state before the events, or null for a stream without
    /// events.</param>
    /// <param name="events">The events to apply, in order.</param>
    /// <returns>The resulting state, never null.</returns>
    protected abstract TState Evolve(TState? state, IReadOnlyList<TEvent> events);

    /// <summary>Refuses a resulting state that breaks the aggregate's rules, by throwing.</summary>
    /// <remarks><see cref="ApplyChanges"/> calls it once for each batch that is not empty; loading
    /// an aggregate does not.</remarks>
    /// <param name="candidate">The state that the new events produce.</param>
    protected abstract void ValidateCandidate(TState candidate);
}
