namespace Gloaming.Agents.Workflows;

/// <summary>The workflow reported a failure during a turn.</summary>
/// <remarks>
/// <para>
/// MAF reports a failure through a workflow error event or an executor failure event. Its
/// exception, when it reported one, is the <see cref="Exception.InnerException"/>.
/// </para>
/// <para>
/// MAF reports a checkpoint store's failure to write during the turn this way too. Argument,
/// checkpoint-restore, request-selection, observer and disposal failures, and the caller's
/// cancellation, keep their own types.
/// </para>
/// </remarks>
public sealed class WorkflowTurnFailedException : Exception
{
    /// <summary>Creates the failure for what the workflow reported.</summary>
    /// <param name="executorId">
    /// The failed executor's ID, or <see langword="null"/> when the workflow reported the failure.
    /// </param>
    /// <param name="innerException">
    /// The reported exception, or <see langword="null"/> when the report carried none.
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
