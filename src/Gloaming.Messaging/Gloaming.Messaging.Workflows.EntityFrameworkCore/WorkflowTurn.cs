namespace Gloaming.Messaging.Workflows;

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

/// <summary>
/// Candidate state and at most one outgoing request, created through <see cref="WorkflowTurn"/>.
/// Persistence belongs to the runner and caller transaction.
/// </summary>
/// <typeparam name="TState">The workflow's state type.</typeparam>
public sealed class WorkflowTurn<TState>
    where TState : class
{
    private WorkflowTurn(
        TState state,
        WorkflowStatus status,
        OutgoingMessage? command,
        string? continuation
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        State = state;
        Status = status;
        Command = command;
        ContinuationName = continuation;
    }

    internal TState State { get; }
    internal WorkflowStatus Status { get; }
    internal OutgoingMessage? Command { get; }
    internal string? ContinuationName { get; }

    /// <summary>Wait for the named reply continuation after atomically enqueueing this command.</summary>
    internal static WorkflowTurn<TState> Request(
        TState state,
        OutgoingMessage command,
        string continueAt
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(continueAt);

        return new(state, WorkflowStatus.Waiting, command, continueAt);
    }

    /// <summary>Persist final state without enqueueing another request.</summary>
    internal static WorkflowTurn<TState> Complete(TState state) =>
        new(state, WorkflowStatus.Completed, null, null);

    /// <summary>Persist paused state awaiting typed external input at the named continuation.</summary>
    internal static WorkflowTurn<TState> WaitForInput(TState state, string continueAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(continueAt);

        return new(state, WorkflowStatus.AwaitingInput, null, continueAt);
    }
}
