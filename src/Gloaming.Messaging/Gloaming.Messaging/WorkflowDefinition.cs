using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>Holds a workflow's bound methods and message contracts, of which only the type, version
/// and names are stored.</summary>
/// <typeparam name="TStart">The input that starts a workflow.</typeparam>
/// <typeparam name="TState">The consumer's state.</typeparam>
public sealed class WorkflowDefinition<TStart, TState>
    where TStart : class
    where TState : class
{
    internal WorkflowDefinition(
        string workflowType,
        int definitionVersion,
        JsonSerializerOptions json,
        Func<WorkflowContext, TStart, WorkflowTurn<TState>> start,
        Dictionary<string, ReplyBinding<TState>> replies,
        Dictionary<string, SignalBinding<TState>> signals
    )
    {
        WorkflowType = workflowType;
        DefinitionVersion = definitionVersion;
        Json = json;
        Start = start;
        Replies = replies;
        Signals = signals;
    }

    /// <summary>The stored workflow type, independent of CLR type names.</summary>
    public string WorkflowType { get; }

    /// <summary>The stored definition version.</summary>
    /// <remarks>A workflow stored under another version is refused until the consumer migrates
    /// it.</remarks>
    public int DefinitionVersion { get; }
    internal JsonSerializerOptions Json { get; }
    internal Func<WorkflowContext, TStart, WorkflowTurn<TState>> Start { get; }
    internal IReadOnlyDictionary<string, ReplyBinding<TState>> Replies { get; }
    internal IReadOnlyDictionary<string, SignalBinding<TState>> Signals { get; }
}
