namespace Gloaming.Messaging;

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
