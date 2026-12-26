namespace Gloaming.Tenancy.AspNetCore;

/// <summary>The options of HTTP tenant establishment.</summary>
public sealed class HttpTenantContextOptions
{
    /// <summary>The requirement of an endpoint that declares none; a tenant is required by
    /// default.</summary>
    public TenantRequirement DefaultRequirement { get; set; } = TenantRequirement.Required;
}
