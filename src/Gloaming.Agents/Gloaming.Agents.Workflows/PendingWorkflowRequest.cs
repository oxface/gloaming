using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Workflows;

/// <summary>A request that a turn raised, with the checkpoint to resume from when it is
/// answered.</summary>
/// <remarks>
/// Store the request ID and the two IDs of the checkpoint to call
/// <see cref="NativeWorkflowExecution.ResumeAsync{TRequest, TResponse}"/> later, also in another
/// process. <see cref="ToString"/> leaves out the data.
/// </remarks>
/// <typeparam name="TRequest">The data type of the request.</typeparam>
/// <param name="RequestId">The ID of the request.</param>
/// <param name="Checkpoint">The last checkpoint of the turn, which holds the request.</param>
/// <param name="Data">What the workflow asks.</param>
public sealed record PendingWorkflowRequest<TRequest>(
    string RequestId,
    CheckpointInfo Checkpoint,
    TRequest Data
)
{
    /// <summary>Returns the IDs of the request and its checkpoint, without the data.</summary>
    /// <returns>The IDs.</returns>
    public override string ToString() =>
        $"{nameof(PendingWorkflowRequest<>)} {{ {nameof(RequestId)} = {RequestId}, {nameof(Checkpoint.SessionId)} = {Checkpoint.SessionId}, {nameof(Checkpoint.CheckpointId)} = {Checkpoint.CheckpointId} }}";
}
