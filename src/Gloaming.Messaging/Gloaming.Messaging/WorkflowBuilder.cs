using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>Explicit method and wire-contract bindings. Construction copies serializer options; Build freezes bindings.</summary>
public sealed class WorkflowBuilder<TStart, TState>
    where TStart : class
    where TState : class
{
    private readonly string _workflowType;
    private readonly int _definitionVersion;
    private readonly JsonSerializerOptions _json;
    private Func<WorkflowContext, TStart, WorkflowTurn<TState>>? _start;
    private readonly Dictionary<string, ReplyBinding<TState>> _replies = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, SignalBinding<TState>> _signals = new(
        StringComparer.Ordinal
    );

    /// <summary>Declare a stable persisted type/version and explicit consumer serializer options.</summary>
    /// <param name="workflowType">The stored workflow type: at most 256 UTF-16 code units, without a
    /// trailing space.</param>
    /// <param name="definitionVersion">The stored definition version, greater than zero.</param>
    /// <param name="serializerOptions">The options for input, state and payloads.</param>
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

    /// <summary>Bind initial business state creation; repeated equal starts do not invoke this method.</summary>
    public WorkflowBuilder<TStart, TState> StartWith(
        Func<WorkflowContext, TStart, WorkflowTurn<TState>> start
    )
    {
        ArgumentNullException.ThrowIfNull(start);
        if (_start is not null)
            throw new InvalidOperationException("Start is already bound.");

        _start = start;
        return this;
    }

    /// <summary>Bind a named continuation to one wire alias/schema and exact typed reply.</summary>
    public WorkflowBuilder<TStart, TState> OnReply<TReply>(
        string continuationName,
        string messageName,
        int schemaVersion,
        Func<WorkflowContext, TState, TReply, WorkflowTurn<TState>> handler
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
                handler(context, state, ReadReply<TReply>(payload))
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

    /// <summary>Bind typed external input. The stored continuation selects this method.</summary>
    public WorkflowBuilder<TStart, TState> OnSignal<TSignal>(
        string continuationName,
        Func<WorkflowContext, TState, TSignal, WorkflowTurn<TState>> handler
    )
        where TSignal : class
    {
        ValidateName(continuationName);
        ArgumentNullException.ThrowIfNull(handler);

        _signals.Add(
            continuationName,
            new(typeof(TSignal), (context, state, signal) =>
                handler(context, state, (TSignal)signal)
            )
        );
        return this;
    }

    /// <summary>Freeze bindings; no graph traversal, method discovery or runtime code generation is performed.</summary>
    public WorkflowDefinition<TStart, TState> Build()
    {
        if (_start is null)
            throw new InvalidOperationException("A start method is required.");

        return new(
            _workflowType,
            _definitionVersion,
            _json,
            _start,
            new(_replies, StringComparer.Ordinal),
            new(_signals, StringComparer.Ordinal)
        );
    }

    private void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_replies.ContainsKey(name) || _signals.ContainsKey(name))
            throw new InvalidOperationException("Continuation names must be unique.");
    }
}
