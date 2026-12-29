using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>Builds a <see cref="WorkflowDefinition{TStart, TState}"/> from explicitly bound
/// handlers and message contracts.</summary>
/// <remarks>The constructor copies the serializer options and <see cref="Build"/> copies the
/// bindings.</remarks>
/// <typeparam name="TStart">The input that starts a workflow.</typeparam>
/// <typeparam name="TState">The consumer's state.</typeparam>
public sealed class WorkflowBuilder<TStart, TState>
    where TStart : class
    where TState : class
{
    private readonly string _workflowType;
    private readonly int _definitionVersion;
    private readonly JsonSerializerOptions _json;
    private IWorkflowStartHandler<TStart, TState>? _start;
    private readonly Dictionary<string, ReplyBinding<TState>> _replies = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, SignalBinding<TState>> _signals = new(
        StringComparer.Ordinal
    );

    /// <summary>Sets the stored workflow type, the definition version and the serializer
    /// options.</summary>
    /// <param name="workflowType">The stored workflow type: at most 256 UTF-16 code units, without a
    /// character below U+0020 or a trailing space.</param>
    /// <param name="definitionVersion">The stored definition version, greater than zero.</param>
    /// <param name="serializerOptions">The options for input, state and payloads.</param>
    /// <exception cref="ArgumentException"><paramref name="workflowType"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="definitionVersion"/> is not
    /// positive.</exception>
    public WorkflowBuilder(
        string workflowType,
        int definitionVersion,
        JsonSerializerOptions serializerOptions
    )
    {
        MessagingStorageRules.AdmitKey(workflowType, nameof(workflowType));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(definitionVersion);
        ArgumentNullException.ThrowIfNull(serializerOptions);

        _workflowType = workflowType;
        _definitionVersion = definitionVersion;
        _json = new(serializerOptions);
        _json.MakeReadOnly(populateMissingResolver: true);
    }

    /// <summary>Binds the handler that decides the first turn from the start input.</summary>
    /// <remarks>A repeated start with equal input does not call it.</remarks>
    /// <param name="handler">The handler, one instance for every workflow.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">A start handler is already bound.</exception>
    public WorkflowBuilder<TStart, TState> StartWith(IWorkflowStartHandler<TStart, TState> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (_start is not null)
            throw new InvalidOperationException("Start is already bound.");

        _start = handler;
        return this;
    }

    /// <summary>Binds a continuation to one message name, schema version and reply type.</summary>
    /// <typeparam name="TReply">The type a reply's payload is read as. Write it when the handler
    /// takes a base type, because the compiler infers the handler's own.</typeparam>
    /// <param name="continuationName">The stored name that a waiting turn gives.</param>
    /// <param name="messageName">The message name a reply must have.</param>
    /// <param name="schemaVersion">The schema version a reply must have, greater than zero.</param>
    /// <param name="handler">The handler of the reply, one instance for every
    /// workflow.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">A name is blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="schemaVersion"/> is not
    /// positive.</exception>
    /// <exception cref="InvalidOperationException">A reply or signal is already bound under
    /// <paramref name="continuationName"/>.</exception>
    public WorkflowBuilder<TStart, TState> OnReply<TReply>(
        string continuationName,
        string messageName,
        int schemaVersion,
        IWorkflowReplyHandler<TState, TReply> handler
    )
        where TReply : class
    {
        ValidateName(continuationName);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);
        ArgumentNullException.ThrowIfNull(handler);

        _replies.Add(
            continuationName,
            new(messageName, schemaVersion, (context, state, payload) =>
                handler.Handle(context, state, ReadReply<TReply>(payload))
            )
        );
        return this;
    }

    private TReply ReadReply<TReply>(JsonElement payload)
        where TReply : class
    {
        try
        {
            if (payload.Deserialize<TReply>(_json) is { } reply)
                return reply;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Reply payload does not fit the bound type.", error);
        }

        throw new InvalidDataException("Reply must not be null.");
    }

    /// <summary>Binds a continuation that a signal of one type runs.</summary>
    /// <typeparam name="TSignal">The signal type. Write it when the handler takes a base type,
    /// because the compiler infers the handler's own.</typeparam>
    /// <param name="continuationName">The stored name that a paused turn gives.</param>
    /// <param name="handler">The handler of the signal, one instance for every
    /// workflow.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="continuationName"/> is
    /// blank.</exception>
    /// <exception cref="InvalidOperationException">A reply or signal is already bound under
    /// <paramref name="continuationName"/>.</exception>
    public WorkflowBuilder<TStart, TState> OnSignal<TSignal>(
        string continuationName,
        IWorkflowSignalHandler<TState, TSignal> handler
    )
        where TSignal : class
    {
        ValidateName(continuationName);
        ArgumentNullException.ThrowIfNull(handler);

        _signals.Add(
            continuationName,
            new(typeof(TSignal), (context, state, signal) =>
                handler.Handle(context, state, (TSignal)signal)
            )
        );
        return this;
    }

    /// <summary>Creates the definition from the bindings so far.</summary>
    /// <returns>A definition that later calls on this builder do not change.</returns>
    /// <exception cref="InvalidOperationException">No start handler is bound.</exception>
    public WorkflowDefinition<TStart, TState> Build()
    {
        if (_start is null)
            throw new InvalidOperationException("A start handler is required.");

        return new(
            _workflowType,
            _definitionVersion,
            _json,
            _start,
            new(_replies, StringComparer.Ordinal),
            new(_signals, StringComparer.Ordinal)
        );
    }

    private void ValidateName(string continuationName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(continuationName);
        if (_replies.ContainsKey(continuationName) || _signals.ContainsKey(continuationName))
            throw new InvalidOperationException("Continuation names must be unique.");
    }
}
