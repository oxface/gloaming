namespace Gloaming.Messaging;

/// <summary>Creates the turn a workflow handler returns; the state type is inferred.</summary>
public static class WorkflowTurn
{
    /// <summary>Creates a turn that enqueues a request and waits for its reply.</summary>
    /// <remarks>The turn is refused when it runs unless the command has the context's command ID as
    /// its message ID, the workflow's tenant and the workflow ID as its correlation ID, and
    /// <paramref name="continueAt"/> names a reply binding.</remarks>
    /// <typeparam name="TState">The workflow's state type.</typeparam>
    /// <param name="state">The state to store.</param>
    /// <param name="command">The request to enqueue with the state.</param>
    /// <param name="continueAt">The name of the reply binding that runs next.</param>
    /// <returns>A waiting turn.</returns>
    /// <exception cref="ArgumentException"><paramref name="continueAt"/> is blank.</exception>
    public static WorkflowTurn<TState> Request<TState>(
        TState state,
        OutgoingMessage command,
        string continueAt
    )
        where TState : class => WorkflowTurn<TState>.Request(state, command, continueAt);

    /// <summary>Creates a turn that completes the workflow without another request.</summary>
    /// <typeparam name="TState">The workflow's state type.</typeparam>
    /// <param name="state">The final state.</param>
    /// <returns>A completed turn.</returns>
    public static WorkflowTurn<TState> Complete<TState>(TState state)
        where TState : class => WorkflowTurn<TState>.Complete(state);

    /// <summary>Creates a turn that pauses the workflow until a signal arrives.</summary>
    /// <typeparam name="TState">The workflow's state type.</typeparam>
    /// <param name="state">The paused state.</param>
    /// <param name="continueAt">The name of the signal binding that runs next.</param>
    /// <returns>A turn awaiting input.</returns>
    /// <exception cref="ArgumentException"><paramref name="continueAt"/> is blank.</exception>
    public static WorkflowTurn<TState> WaitForInput<TState>(TState state, string continueAt)
        where TState : class => WorkflowTurn<TState>.WaitForInput(state, continueAt);
}
