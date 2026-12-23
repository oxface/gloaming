namespace Gloaming.Messaging.Workflows;

/// <summary>Identity within a workflow type; optional tenant metadata must be admitted by the consumer.</summary>
/// <param name="Id">Nonempty instance ID, unique within the workflow type across tenants.</param>
/// <param name="TenantKey">Optional nonblank opaque tenant metadata, matched on every lookup; it does not authenticate the caller. At most 256 UTF-16 code units, without a trailing space.</param>
public sealed record WorkflowKey(Guid Id, string? TenantKey = null);
