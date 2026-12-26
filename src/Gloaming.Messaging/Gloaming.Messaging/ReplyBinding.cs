using System.Text.Json;

namespace Gloaming.Messaging;

internal sealed record ReplyBinding<TState>(
    string MessageName,
    int SchemaVersion,
    Func<WorkflowContext, TState, JsonElement, WorkflowTurn<TState>> Invoke
)
    where TState : class;
