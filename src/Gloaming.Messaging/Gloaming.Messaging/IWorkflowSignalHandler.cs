namespace Gloaming.Messaging;

/// <summary>Decides how a paused workflow continues after a signal.</summary>
/// <remarks>
/// <para>
/// <see cref="IWorkflow{TStart, TState}.SignalAsync"/> calls it when the workflow is paused at the
/// continuation that the handler is bound to and the signal has the bound type. Only this handler
/// runs, not the start or an earlier one.
/// </para>
/// <para>
/// A signal has no identity, so a repeat is not recognized: it calls the handler again when the
/// workflow is paused at the same continuation again. The caller of the operation checks and
/// authorizes the signal.
/// </para>
/// <para>
/// Only decide: return the turn, and the workflow writes it. The call runs inside the caller's open
/// transaction, without a cancellation token, and other turns of the workflow wait until that
/// transaction ends. Do not end it, publish, or call something that commits elsewhere, because a
/// crash after that would lose the turn and keep the effect. Work for another system is the request
/// that the turn returns. After a rollback the workflow is paused as before, and the handler can
/// run again. The state may hold new IDs or the current time: it is stored as returned, and another
/// attempt chooses its own.
/// </para>
/// <para>
/// The definition holds one instance for all workflows, so calls can run at the same time. Its
/// fields may hold what all of them can share, such as settings, but no scoped service and nothing
/// about one workflow: what a later handler needs belongs in the state.
/// </para>
/// </remarks>
/// <typeparam name="TState">The consumer's state.</typeparam>
/// <typeparam name="TSignal">The signal type of the binding, or a base type of it.</typeparam>
public interface IWorkflowSignalHandler<TState, in TSignal>
    where TState : class
    where TSignal : class
{
    /// <summary>Returns the next state, with the request to send, the signal to wait for or the
    /// completion.</summary>
    /// <remarks>An exception from it reaches the caller of
    /// <see cref="IWorkflow{TStart, TState}.SignalAsync"/> unchanged, and the workflow stays
    /// paused. Null or an invalid turn makes the operation throw
    /// <see cref="InvalidOperationException"/>. A state that can't be written and read back with
    /// the definition's JSON options makes it throw
    /// <see cref="System.Text.Json.JsonException"/>.</remarks>
    /// <param name="context">The workflow's key and the ID that a request must have.</param>
    /// <param name="state">The stored state, read for this call. Only the state in the returned
    /// turn is stored.</param>
    /// <param name="signal">The caller's signal. It is not stored, so put what a later handler
    /// needs in the state.</param>
    /// <returns>The turn to store.</returns>
    WorkflowTurn<TState> Handle(WorkflowContext context, TState state, TSignal signal);
}
