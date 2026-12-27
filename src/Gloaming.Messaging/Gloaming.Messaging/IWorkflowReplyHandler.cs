namespace Gloaming.Messaging;

/// <summary>Decides how a workflow continues after the reply to its request.</summary>
/// <remarks>
/// <para>
/// <see cref="IWorkflow{TStart, TState}.HandleReplyAsync"/> calls it when the workflow waits at the
/// continuation that the handler is bound to and the reply answers the pending request, in the
/// workflow's tenant and with the bound message name and version. Only this handler runs, not the
/// start or an earlier one. A repeat of a reply that was handled does not call it.
/// </para>
/// <para>
/// Whether the producer may answer and whether the outcome makes sense is not checked: compare the
/// reply with what the state says was requested.
/// </para>
/// <para>
/// Only decide: return the turn, and the workflow writes it. The call runs inside the caller's open
/// transaction, without a cancellation token, and other turns of the workflow wait until that
/// transaction ends. Do not end it, publish, or call something that commits elsewhere, because a
/// crash after that would lose the turn and keep the effect. Work for another system is the request
/// that the turn returns. After a rollback the handler can run again for the same reply. The state
/// may hold new IDs or the current time: it is stored as returned, and another attempt chooses its
/// own.
/// </para>
/// <para>
/// The definition holds one instance for all workflows, so calls can run at the same time. Its
/// fields may hold what all of them can share, such as settings, but no scoped service and nothing
/// about one workflow: what a later handler needs belongs in the state.
/// </para>
/// </remarks>
/// <typeparam name="TState">The consumer's state.</typeparam>
/// <typeparam name="TReply">The reply type of the binding, or a base type of it.</typeparam>
public interface IWorkflowReplyHandler<TState, in TReply>
    where TState : class
    where TReply : class
{
    /// <summary>Returns the next state, with the request to send, the signal to wait for or the
    /// completion.</summary>
    /// <remarks>An exception from it reaches the caller of
    /// <see cref="IWorkflow{TStart, TState}.HandleReplyAsync"/> unchanged, and the workflow keeps
    /// waiting for the reply. Throw for a reply that is not valid, and return a turn for a refusal
    /// that the process expects. Null or an invalid turn makes the operation throw
    /// <see cref="InvalidOperationException"/>. A state that can't be written and read back with
    /// the definition's JSON options makes it throw
    /// <see cref="System.Text.Json.JsonException"/>.</remarks>
    /// <param name="context">The workflow's key, the ID that a request must have and the reply's
    /// message ID.</param>
    /// <param name="state">The stored state, read for this call. Only the state in the returned
    /// turn is stored.</param>
    /// <param name="reply">The reply's payload, never null.</param>
    /// <returns>The turn to store.</returns>
    WorkflowTurn<TState> Handle(WorkflowContext context, TState state, TReply reply);
}
