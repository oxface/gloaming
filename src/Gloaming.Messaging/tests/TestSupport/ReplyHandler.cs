namespace Gloaming.Messaging.TestSupport;

// A reply handler written as a lambda, for a definition that one test needs.
public sealed class ReplyHandler<TState, TReply>(
    Func<WorkflowContext, TState, TReply, WorkflowTurn<TState>> handle
) : IWorkflowReplyHandler<TState, TReply>
    where TState : class
    where TReply : class
{
    public WorkflowTurn<TState> Handle(WorkflowContext context, TState state, TReply reply) =>
        handle(context, state, reply);
}
