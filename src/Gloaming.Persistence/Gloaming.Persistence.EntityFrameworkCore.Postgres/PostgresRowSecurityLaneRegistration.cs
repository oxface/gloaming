using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Registers a tenantless lane: a distinct DbContext type whose separate login reads and
/// writes across tenants only through the deployed <c>gloaming_tenant_exempt</c> policy. The
/// consumer binds the lane's connection and provisions its login and role.</summary>
public static class PostgresRowSecurityLaneRegistration
{
    /// <summary>Registers the scoped lane interceptor for <typeparamref name="TLane"/>.</summary>
    public static IServiceCollection AddPostgresRowSecurityLane<TLane>(
        this IServiceCollection services
    )
        where TLane : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<PostgresRowSecurityLaneInterceptor<TLane>>();
        return services;
    }

    /// <summary>Installs the lane interceptor. On each connection EF opens and each transaction
    /// the lane begins, it verifies that the login holds the privileges of
    /// <paramref name="exemptRole"/> and is neither a superuser nor <c>BYPASSRLS</c>, and it
    /// rejects commands on any connection it hasn't verified. Every operation needs an
    /// established <c>TenantContext.Tenantless()</c>. The lane model must declare no
    /// <c>HasTenantOwnership</c>, <c>WithRls</c> or <c>WithRlsPolicy</c>, and the same context
    /// type must not install <c>UseRls</c>. Use scoped, unpooled DbContext options with the
    /// operation's provider.</summary>
    /// <param name="options">The lane context's scoped options.</param>
    /// <param name="provider">The operation's scoped service provider.</param>
    /// <param name="exemptRole">The exempt role the deployed policies name: an unquoted
    /// lowercase PostgreSQL role name. Every lane context of one type within an operation scope
    /// uses the same role.</param>
    public static DbContextOptionsBuilder UseRlsLane<TLane>(
        this DbContextOptionsBuilder options,
        IServiceProvider provider,
        string exemptRole
    )
        where TLane : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);
        TenantRowSecurityExtensions.ValidateRole(exemptRole, nameof(exemptRole));

        var installed = options.Options.FindExtension<CoreOptionsExtension>()?.Interceptors;
        if (installed?.Any(interceptor => interceptor is PostgresTenantInterceptor<TLane>) == true)
            throw new InvalidOperationException(
                "A DbContext type installs either UseRls or UseRlsLane, not both."
            );

        var lane = provider.GetRequiredService<PostgresRowSecurityLaneInterceptor<TLane>>();
        lane.Use(exemptRole);
        if (
            installed?.Any(interceptor => interceptor is PostgresRowSecurityLaneInterceptor<TLane>)
            != true
        )
            options.AddInterceptors(lane);

        return options;
    }
}
