using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy;

/// <summary>Registers the tenant context of an operation scope with dependency injection.</summary>
public static class TenantContextServiceCollectionExtensions
{
    /// <summary>Registers a scoped <see cref="TenantContextAccessor"/> as the scope's
    /// <see cref="ITenantContextAccessor"/> and <see cref="ITenantContextInitializer"/>.</summary>
    /// <remarks>
    /// <para>The context that the host initializes in a scope is the one that business code reads
    /// there. It neither selects a tenant nor decides who may work in one; the host initializes
    /// each scope. HTTP hosts call the ASP.NET Core package's registration instead, which includes
    /// this one.</para>
    /// <para>A host whose scopes must start initialized, such as a worker that begins a
    /// row-security transaction before any handler runs, registers its own scoped
    /// <see cref="TenantContextAccessor"/> after this call. A later call replaces that
    /// registration; without one in between, a second call changes nothing that a scope
    /// resolves.</para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddTenantContext(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddScoped<ITenantContextInitializer>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        return services;
    }
}
