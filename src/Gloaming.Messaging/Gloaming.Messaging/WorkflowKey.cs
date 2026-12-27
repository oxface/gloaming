namespace Gloaming.Messaging;

/// <summary>Identifies one workflow of a workflow type, and its tenant.</summary>
/// <remarks>Neither part grants authority.</remarks>
public sealed record WorkflowKey
{
    /// <summary>Checks the identity without contacting a database.</summary>
    /// <param name="id">The workflow's ID, unique within the workflow type across tenants.</param>
    /// <param name="tenantKey">The tenant, or null for none. Every lookup matches it.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="id"/> is empty.</exception>
    /// <exception cref="ArgumentException"><paramref name="tenantKey"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    public WorkflowKey(Guid id, string? tenantKey = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        if (tenantKey is not null)
            MessagingStorageRules.AdmitKey(tenantKey, nameof(tenantKey));

        Id = id;
        TenantKey = tenantKey;
    }

    /// <summary>The workflow's ID.</summary>
    public Guid Id { get; }

    /// <summary>The tenant, or null for none.</summary>
    public string? TenantKey { get; }
}
