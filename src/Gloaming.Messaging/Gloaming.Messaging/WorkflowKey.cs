namespace Gloaming.Messaging;

/// <summary>Identifies one workflow of a workflow type, and its tenant.</summary>
/// <param name="Id">A nonempty ID, unique within the workflow type across tenants.</param>
/// <param name="TenantKey">The tenant, or null, nonblank, of at most 256 UTF-16 code units and
/// without a trailing space; every lookup matches it, and it does not authenticate the
/// caller.</param>
public sealed record WorkflowKey(Guid Id, string? TenantKey = null);
