namespace Gloaming.Agents.Workflows;

/// <summary>
/// The native workflow reported a failure during a turn, through a workflow error event or an
/// executor failure event. The native exception, when one was reported, is the
/// <see cref="Exception.InnerException"/>.
/// </summary>
/// <remarks>
/// MAF reports a checkpoint store's failure to write during the turn this way too. Argument,
/// checkpoint-restore, request-selection, observer and disposal failures, and the caller's
/// cancellation, keep their own types.
/// </remarks>
public sealed class WorkflowTurnFailedException : Exception
{
    /// <summary>Creates the failure for a native report.</summary>
    /// <param name="executorId">
    /// The failed executor's ID, or <see langword="null"/> when the workflow reported the failure.
    /// </param>
    /// <param name="innerException">
    /// The reported native exception, or <see langword="null"/> when the report carried none.
    /// </param>
    public WorkflowTurnFailedException(string? executorId, Exception? innerException)
        : base(
            executorId is null
                ? "The native workflow reported a failure."
                : "A native workflow executor reported a failure.",
            innerException
        )
    {
        ExecutorId = executorId;
    }

    /// <summary>
    /// The failed executor's ID, or <see langword="null"/> when the workflow reported the failure.
    /// </summary>
    public string? ExecutorId { get; }
}
