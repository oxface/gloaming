using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Registers scoped native PostgreSQL tenant transaction setup without choosing admission or deploying policies.</summary>
public static class PostgresTenantRegistration
{
    /// <summary>Registers automatic tenant setup for caller-owned native transactions.</summary>
    public static IServiceCollection AddPostgresTenantRowSecurity<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<PostgresTenantInterceptor<TContext>>();
        services.TryAddScoped<RlsTransactionLifetimes>();
        return services.TryAddGloamingCapability<TContext>(
            TenantRowSecurityExtensions.Capability,
            CapabilityPhase.Validate,
            (provider, context) =>
                provider
                    .GetRequiredService<PostgresTenantInterceptor<TContext>>()
                    .ValidateSave(context)
        );
    }

    /// <summary>Installs the native transaction/connection/command interceptor and existing save
    /// capabilities. Use scoped, unpooled DbContext options with the operation's provider,
    /// including for a context built on another context's connection.</summary>
    /// <param name="options">The context's scoped options.</param>
    /// <param name="provider">The operation's scoped service provider.</param>
    /// <param name="scope">Whether commands outside a transaction may use a connection EF opened
    /// for this context. Every context of one type within an operation scope uses the same value.</param>
    /// <param name="adoption">Whether this context may adopt, through <c>UseTransaction</c>, an open
    /// transaction that another selected context in the same operation scope began and initialized
    /// for this context's setting and the operation tenant. Every context of one type within an
    /// operation scope uses the same value.</param>
    public static DbContextOptionsBuilder UseRls<TContext>(
        this DbContextOptionsBuilder options,
        IServiceProvider provider,
        RlsScope scope = RlsScope.Transaction,
        RlsAdoption adoption = RlsAdoption.Reject
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);
        if (!Enum.IsDefined(scope))
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown RLS scope.");

        if (!Enum.IsDefined(adoption))
            throw new ArgumentOutOfRangeException(
                nameof(adoption),
                adoption,
                "Unknown RLS adoption."
            );

        options.ConfigureGloamingCapabilities<TContext>(provider);
        var interceptor = provider.GetRequiredService<PostgresTenantInterceptor<TContext>>();
        interceptor.Use(scope, adoption);
        if (
            options
                .Options.FindExtension<CoreOptionsExtension>()
                ?.Interceptors?.Any(installed => installed is PostgresTenantInterceptor<TContext>)
            != true
        )
            options.AddInterceptors(interceptor);

        return options;
    }
}
