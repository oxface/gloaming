using Microsoft.AspNetCore.Builder;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Selects whether an endpoint requires a tenant.</summary>
public static class HttpTenantContextEndpointConventionBuilderExtensions
{
    /// <summary>Requires a selected tenant independently of native authorization policies.</summary>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantRequirementAttribute(TenantRequirement.Required));

    /// <summary>Permits explicit tenantless execution while retaining a successfully selected tenant.</summary>
    public static TBuilder AllowTenantless<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantRequirementAttribute(TenantRequirement.TenantlessAllowed));
}
