namespace Gloaming.Agents.Workflows;

/// <summary>The workflow reported a failure during a turn.</summary>
/// <remarks>
/// <para>
/// MAF reports a failure through a workflow error event or an executor failure event. Its
/// exception, when it reported one, is the <see cref="Exception.InnerException"/>.
/// </para>
/// <para>
/// A checkpoint store's failure to write during the turn is reported this way too, also when it is
/// an <see cref="OperationCanceledException"/> and the caller cancelled nothing. The store's
/// exception is then the inner one, and <see cref="ExecutorId"/> is null. A failed write in the
/// superstep in which an executor halts the workflow is not reported. Argument,
/// checkpoint-restore, request-selection, observer and disposal failures keep their own types.
/// </para>
/// <para>
/// After the caller cancelled, a turn with checkpoints throws
/// <see cref="OperationCanceledException"/> with the caller's token for a reported failure that is
/// another cancellation or has a <see cref="System.Data.Common.DbException"/> in its chain. Its
/// inner exception is that other cancellation or, for the database, this exception. The same two
/// kinds of failure of a checkpoint restore are the inner exception directly. A turn without
/// checkpoints does this for a reported cancellation only.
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
