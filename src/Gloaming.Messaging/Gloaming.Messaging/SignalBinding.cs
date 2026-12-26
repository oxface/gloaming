namespace Gloaming.Messaging;

internal sealed record SignalBinding<TState>(
    Type SignalType,
    Func<WorkflowContext, TState, object, WorkflowTurn<TState>> Invoke
)
    where TState : class;
