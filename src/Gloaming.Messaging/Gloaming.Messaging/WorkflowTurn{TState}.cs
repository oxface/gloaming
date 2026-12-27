namespace Gloaming.Messaging;

/// <summary>Holds the state a workflow handler proposes and at most one outgoing request.</summary>
/// <remarks>Create it through <see cref="WorkflowTurn"/>. The workflow store writes it in the
/// caller's transaction.</remarks>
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

    internal static WorkflowTurn<TState> Complete(TState state) =>
        new(state, WorkflowStatus.Completed, null, null);

    internal static WorkflowTurn<TState> WaitForInput(TState state, string continueAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(continueAt);

        return new(state, WorkflowStatus.AwaitingInput, null, continueAt);
    }
}
