namespace Gloaming.Messaging;

/// <summary>Creates the turn a workflow handler returns; the state type is inferred.</summary>
public static class WorkflowTurn
{
    /// <summary>Wait for the named reply continuation after atomically enqueueing this command.</summary>
    /// <typeparam name="TState">The workflow's state type.</typeparam>
    /// <param name="state">The candidate state.</param>
    /// <param name="command">The request to enqueue with the state.</param>
    /// <param name="continueAt">The reply continuation that resumes the workflow.</param>
    /// <returns>A waiting turn.</returns>
    public static WorkflowTurn<TState> Request<TState>(
        TState state,
        OutgoingMessage command,
        string continueAt
    )
        where TState : class => WorkflowTurn<TState>.Request(state, command, continueAt);

    /// <summary>Persist final state without enqueueing another request.</summary>
    /// <typeparam name="TState">The workflow's state type.</typeparam>
    /// <param name="state">The final state.</param>
    /// <returns>A completed turn.</returns>
    public static WorkflowTurn<TState> Complete<TState>(TState state)
        where TState : class => WorkflowTurn<TState>.Complete(state);

    /// <summary>Persist paused state awaiting typed external input at the named continuation.</summary>
    /// <typeparam name="TState">The workflow's state type.</typeparam>
    /// <param name="state">The paused state.</param>
    /// <param name="continueAt">The signal continuation that resumes the workflow.</param>
    /// <returns>A turn awaiting input.</returns>
    public static WorkflowTurn<TState> WaitForInput<TState>(TState state, string continueAt)
        where TState : class => WorkflowTurn<TState>.WaitForInput(state, continueAt);
}
