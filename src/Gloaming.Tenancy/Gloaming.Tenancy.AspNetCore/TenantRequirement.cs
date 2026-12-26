namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Whether an endpoint requires a tenant.</summary>
public enum TenantRequirement
{
    /// <summary>The request needs a tenant before the endpoint executes.</summary>
    Required = 1,

    /// <summary>The resolver may return a tenantless context, which grants no unrestricted
    /// access.</summary>
    TenantlessAllowed = 2,
}
