namespace Gloaming.Messaging;

/// <summary>Decides the first turn of a new workflow.</summary>
/// <remarks>
/// <para>
/// <see cref="IWorkflow{TStart, TState}.StartAsync"/> calls it when it finds no workflow for the
/// key. An equal start of a stored workflow does not call it, and no reply or signal does: nothing
/// replays it.
/// </para>
/// <para>
/// Only decide: return the turn, and the workflow writes it. The call runs inside the caller's open
/// transaction, without a cancellation token. Do not end that transaction, publish, or call
/// something that commits elsewhere, because a crash after that would lose the turn and keep the
/// effect. Work for another system is the request that the turn returns.
/// </para>
/// <para>
/// The handler can run again for the same workflow after a rollback, and for both of two equal
/// starts that compete, where only the stored one's request is sent. The state may hold new IDs or
/// the current time: it is stored as returned, and another attempt chooses its own.
/// </para>
/// <para>
/// The definition holds one instance for all workflows, so calls can run at the same time. Its
/// fields may hold what all of them can share, such as settings, but no scoped service and nothing
/// about one workflow.
/// </para>
/// </remarks>
/// <typeparam name="TStart">The input that starts a workflow.</typeparam>
/// <typeparam name="TState">The consumer's state.</typeparam>
public interface IWorkflowStartHandler<in TStart, TState>
    where TStart : class
    where TState : class
{
    /// <summary>Returns the first state, with the request to send, the signal to wait for or the
    /// completion.</summary>
    /// <remarks>An exception from it reaches the caller of
    /// <see cref="IWorkflow{TStart, TState}.StartAsync"/> unchanged, and no workflow is stored.
    /// Null or an invalid turn makes the start throw <see cref="InvalidOperationException"/>.
    /// A state that can't be written and read back with the definition's JSON options makes it
    /// throw <see cref="System.Text.Json.JsonException"/>.</remarks>
    /// <param name="context">The workflow's key and the ID that a request must have.</param>
    /// <param name="input">The caller's input. It is already serialized for storage, so a change to
    /// it is not stored.</param>
    /// <returns>The turn to store.</returns>
    WorkflowTurn<TState> Handle(WorkflowContext context, TStart input);
}
