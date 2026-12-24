namespace Gloaming.Messaging;

/// <summary>Detached typed view of persisted or proposed progress. A returned write snapshot is not a commit receipt.</summary>
/// <param name="Key">The instance identity and tenant metadata.</param>
/// <param name="DefinitionVersion">The registered definition version that wrote the progress.</param>
/// <param name="Version">The instance version, incremented by each accepted turn.</param>
/// <param name="Status">The technical lifecycle of the persisted or proposed progress.</param>
/// <param name="ContinuationName">The saved reply or signal binding to invoke next, or null when the workflow is completed.</param>
/// <param name="PendingCommandId">The ID of the request awaiting its reply while <paramref name="Status"/> is <see cref="WorkflowStatus.Waiting"/>; otherwise null.</param>
/// <param name="State">A detached copy of the consumer state, round-tripped through its stored or proposed JSON.</param>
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
