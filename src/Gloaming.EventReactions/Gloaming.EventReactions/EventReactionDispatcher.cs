namespace Gloaming.EventReactions;

/// <summary>Runs the reactions to the events of its sink and of the buffers it is given, in waves
/// until no event is left.</summary>
/// <remarks>It saves and commits nothing. It is not thread-safe: use it for one operation at a
/// time. A dispatch that fails leaves it unusable.</remarks>
/// <typeparam name="TModule">The type that names the consumer's module, so that each module has its
/// own registry, sink and dispatcher.</typeparam>
public sealed class EventReactionDispatcher<TModule>
{
    private readonly EventReactionRegistry<TModule> _registry;
    private readonly PendingEvents _sink;
    private readonly int _maxInvocations;
    private bool _executing;
    private bool _failed;

    /// <summary>Creates a dispatcher over a registry and a sink, with a limit on the reaction calls
    /// of one dispatch.</summary>
    /// <remarks>It freezes the registry.</remarks>
    /// <param name="registry">The module's reactions.</param>
    /// <param name="sink">The buffer behind <see cref="Sink"/>.</param>
    /// <param name="maxReactionInvocations">The most reaction calls that one dispatch makes, across
    /// all its waves.</param>
    /// <exception cref="ArgumentOutOfRangeException">The limit is zero or negative.</exception>
    public EventReactionDispatcher(
        EventReactionRegistry<TModule> registry,
        PendingEvents sink,
        int maxReactionInvocations = 128
    )
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReactionInvocations);

        _registry = registry;
        _sink = sink;
        _maxInvocations = maxReactionInvocations;
        registry.Freeze();
    }

    /// <summary>The sink whose events each dispatch takes together with those of the given
    /// buffers.</summary>
    public IEventSink Sink => _sink;

    /// <summary>The number of events in the sink that no dispatch has taken yet.</summary>
    public int PendingCount => _sink.Count;

    /// <summary>Runs the reactions to all pending events synchronously, including events that the
    /// reactions raise.</summary>
    /// <remarks>Each wave collects the sources again, takes the pending events and runs their
    /// reactions in the order the events were raised. A reaction that doesn't implement
    /// <see cref="ISynchronousEventReaction{TEvent}"/> fails the dispatch when its event is
    /// reached, after earlier reactions have run.</remarks>
    /// <param name="sources">The buffers to take events from besides the sink.</param>
    /// <exception cref="InvalidOperationException">A reaction is asynchronous only, an event's type
    /// has no registered reaction, the dispatch needs more reaction calls than its limit, a
    /// reaction started a nested dispatch, or an earlier dispatch failed.</exception>
    public void Dispatch(IPendingEventSource sources)
    {
        ArgumentNullException.ThrowIfNull(sources);

        Enter();
        try
        {
            int invocations = 0;
            while (true)
            {
                var batch = Collect(sources);
                CheckHealthy();
                if (batch.Length == 0)
                    return;

                foreach (var eventData in batch)
                {
                    foreach (var reaction in _registry.For(eventData))
                    {
                        if (reaction.Sync is null)
                            throw new InvalidOperationException(
                                "An async-only reaction requires asynchronous saving."
                            );

                        Count(ref invocations);

                        reaction.Sync(eventData);
                        CheckHealthy();
                    }
                }
            }
        }
        catch
        {
            _failed = true;
            throw;
        }
        finally
        {
            _executing = false;
        }
    }

    /// <summary>Runs the reactions to all pending events, awaiting each in turn, including events
    /// that the reactions raise.</summary>
    /// <remarks>Waves and order are those of <see cref="Dispatch"/>.</remarks>
    /// <param name="sources">The buffers to take events from besides the sink.</param>
    /// <param name="cancellationToken">Stops the dispatch before the next wave or reaction, and is
    /// passed to each reaction.</param>
    /// <returns>A task that completes when no event is left.</returns>
    /// <exception cref="InvalidOperationException">An event's type has no registered reaction, the
    /// dispatch needs more reaction calls than its limit, a reaction started a nested dispatch, or
    /// an earlier dispatch failed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before a wave or a
    /// reaction.</exception>
    public async Task DispatchAsync(
        IPendingEventSource sources,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(sources);

        Enter();
        try
        {
            int invocations = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var batch = Collect(sources);
                CheckHealthy();
                if (batch.Length == 0)
                    return;

                foreach (var eventData in batch)
                {
                    foreach (var reaction in _registry.For(eventData))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        Count(ref invocations);

                        await reaction.Async(eventData, cancellationToken);
                        CheckHealthy();
                    }
                }
            }
        }
        catch
        {
            _failed = true;
            throw;
        }
        finally
        {
            _executing = false;
        }
    }

    private object[] Collect(IPendingEventSource sources) =>
        new[] { _sink }
            .Concat(sources.Collect())
            .Distinct()
            .SelectMany(source => source.TakeAll())
            .OrderBy(occurrence => occurrence.Sequence)
            .Select(occurrence => occurrence.Event)
            .ToArray();

    private void Enter()
    {
        if (_executing || _failed)
        {
            _failed = true;
            throw new InvalidOperationException(
                "Discard a failed dispatcher; nested dispatch is unsupported."
            );
        }

        _executing = true;
    }

    private void Count(ref int invocations)
    {
        if (invocations >= _maxInvocations)
            throw new InvalidOperationException(
                "The reaction invocation limit was exceeded; roll back the operation."
            );

        invocations++;
    }

    private void CheckHealthy()
    {
        if (_failed)
            throw new InvalidOperationException("A nested dispatch invalidated the operation.");
    }
}
