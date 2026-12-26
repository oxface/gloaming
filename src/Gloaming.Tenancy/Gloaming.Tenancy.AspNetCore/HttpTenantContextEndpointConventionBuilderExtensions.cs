using Microsoft.AspNetCore.Builder;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Declares on endpoints whether they require a tenant.</summary>
public static class HttpTenantContextEndpointConventionBuilderExtensions
{
    /// <summary>Declares that the endpoint requires a tenant.</summary>
    /// <remarks>The requirement is independent of authorization policies.</remarks>
    /// <typeparam name="TBuilder">The convention builder.</typeparam>
    /// <param name="builder">The endpoints to declare it on.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantRequirementAttribute(TenantRequirement.Required));

    /// <summary>Declares that the endpoint also accepts a tenantless context.</summary>
    /// <remarks>A tenant that the resolver returns is still established.</remarks>
    /// <typeparam name="TBuilder">The convention builder.</typeparam>
    /// <param name="builder">The endpoints to declare it on.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static TBuilder AllowTenantless<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantRequirementAttribute(TenantRequirement.TenantlessAllowed));
}
