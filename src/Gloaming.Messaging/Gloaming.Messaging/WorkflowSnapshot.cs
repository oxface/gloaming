namespace Gloaming.Messaging;

/// <summary>A typed copy of a workflow's stored or proposed progress.</summary>
/// <remarks>A snapshot returned by a write does not show that the caller committed it.</remarks>
/// <typeparam name="TState">The consumer's state.</typeparam>
/// <param name="Key">The workflow's ID and tenant.</param>
/// <param name="DefinitionVersion">The definition version that wrote the progress.</param>
/// <param name="Version">The workflow's version, incremented by each accepted turn.</param>
/// <param name="Status">Whether the workflow waits for a reply, waits for input or is
/// completed.</param>
/// <param name="ContinuationName">The reply or signal binding that runs next, or null when the
/// workflow is completed.</param>
/// <param name="PendingCommandId">The ID of the request awaiting its reply while
/// <paramref name="Status"/> is <see cref="WorkflowStatus.Waiting"/>; otherwise null.</param>
/// <param name="State">A copy of the consumer's state, read back from its JSON.</param>
public sealed record WorkflowSnapshot<TState>(
    WorkflowKey Key,
    int DefinitionVersion,
    long Version,
    WorkflowStatus Status,
    string? ContinuationName,
    Guid? PendingCommandId,
    TState State
)
    where TState : class
{
    /// <summary>Names the instance without its state or tenant.</summary>
    /// <returns>The ID, definition version, instance version and status.</returns>
    public override string ToString() =>
        $"{nameof(WorkflowSnapshot<>)} {{ {nameof(Key.Id)} = {Key.Id}, {nameof(DefinitionVersion)} = {DefinitionVersion}, {nameof(Version)} = {Version}, {nameof(Status)} = {Status} }}";
}
