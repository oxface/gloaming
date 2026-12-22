using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy;

/// <summary>Native service registration of the operation tenant context.</summary>
public static class TenantContextServiceCollectionExtensions
{
    /// <summary>
    /// Registers a scoped <see cref="TenantContextAccessor"/> and resolves
    /// <see cref="ITenantContextAccessor"/> and <see cref="ITenantContextInitializer"/> to it, so the
    /// context a host initializes in a scope is the one business code reads there.
    /// </summary>
    /// <remarks>Registers no tenant selection or admission; the host initializes each scope. HTTP
    /// hosts call the ASP.NET Core package's registration instead, which includes this one.
    /// <para>Calling this again changes nothing a scope resolves. A host whose scopes must start
    /// initialized, such as a worker that begins a row-security transaction before any handler runs,
    /// registers its own scoped <see cref="TenantContextAccessor"/> after this call. A later call
    /// replaces that registration.</para></remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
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
