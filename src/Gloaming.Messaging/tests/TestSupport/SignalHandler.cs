namespace Gloaming.Messaging.TestSupport;

// A signal handler written as a lambda, for a definition that one test needs.
public sealed class SignalHandler<TState, TSignal>(
    Func<WorkflowContext, TState, TSignal, WorkflowTurn<TState>> handle
) : IWorkflowSignalHandler<TState, TSignal>
    where TState : class
    where TSignal : class
{
    public WorkflowTurn<TState> Handle(WorkflowContext context, TState state, TSignal signal) =>
        handle(context, state, signal);
}
