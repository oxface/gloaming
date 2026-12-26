namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>One row of a workflow table, as a store reads and writes it.</summary>
/// <param name="WorkflowType">The definition's stable type, part of the primary key.</param>
/// <param name="Id">The workflow's ID, unique within its type across tenants.</param>
/// <param name="TenantKey">The tenant the workflow was started for, or null.</param>
/// <param name="DefinitionVersion">The version of the definition that started the workflow.</param>
/// <param name="Version">The number of accepted turns, including the start.</param>
/// <param name="Status">Whether the workflow waits for a reply, waits for input or is
/// completed.</param>
/// <param name="ContinuationName">The reply or signal binding that runs next, or null once the workflow is completed.</param>
/// <param name="PendingCommandId">The message ID of the request awaiting its reply, or null.</param>
/// <param name="InitialInput">The start input as JSON text, compared with a repeated start's.</param>
/// <param name="State">The consumer's state as JSON text.</param>
/// <param name="Operations">The requested operations and their outcomes as JSON text.</param>
public sealed record RetainedWorkflow(
    string WorkflowType,
    Guid Id,
    string? TenantKey,
    int DefinitionVersion,
    long Version,
    WorkflowStatus Status,
    string? ContinuationName,
    Guid? PendingCommandId,
    string InitialInput,
    string State,
    string Operations
)
{
    /// <summary>Names the row without its JSON values, which can hold business data.</summary>
    /// <returns>The type, ID, version and status.</returns>
    public override string ToString() =>
        $"{nameof(RetainedWorkflow)} {{ {nameof(WorkflowType)} = {WorkflowType}, {nameof(Id)} = {Id}, {nameof(Version)} = {Version}, {nameof(Status)} = {Status} }}";
}
