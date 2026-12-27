namespace Gloaming.Messaging.TestSupport;

// A start handler written as a lambda, for a definition that one test needs.
public sealed class StartHandler<TStart, TState>(
    Func<WorkflowContext, TStart, WorkflowTurn<TState>> handle
) : IWorkflowStartHandler<TStart, TState>
    where TStart : class
    where TState : class
{
    public WorkflowTurn<TState> Handle(WorkflowContext context, TStart input) =>
        handle(context, input);
}
