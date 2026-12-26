using Gloaming.EntityFrameworkCore;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Registers PostgreSQL tenant row security for a context with dependency
/// injection.</summary>
/// <remarks>The registration decides nothing about who may work in a tenant and deploys no
/// policy.</remarks>
public static class PostgresTenantRlsServiceCollectionExtensions
{
    /// <summary>Registers the tenant setup of row security for <typeparamref name="TContext"/> and
    /// installs it on the context's options.</summary>
    /// <remarks>
    /// <para>It installs the setup and the save coordinator on the options that EF's dependency
    /// injection builds for <typeparamref name="TContext"/>, as
    /// <see cref="PostgresTenantRlsDbContextOptionsBuilderExtensions.UseRls{TContext}"/> does on
    /// options built by hand. Register that context with scoped <c>AddDbContext</c>. The
    /// application begins the transactions.</para>
    /// <para>It also records the checks of
    /// <see cref="TenantRls.VerifyAsync(DbContext, string, CancellationToken)"/> under the key
    /// <c>typeof(TContext)</c>, so that <c>VerifyGloamingStorageAsync</c> makes them on the
    /// connection it is given, which must be the runtime login's. That call creates a
    /// <typeparamref name="TContext"/> in a scope of its own to read its model, and fails when the
    /// context can't be created without a current tenant.</para>
    /// </remarks>
    /// <typeparam name="TContext">The protected context type.</typeparam>
    /// <param name="services">The application's services.</param>
    /// <param name="scope">Whether commands outside a transaction may use a connection EF opened
    /// for a <typeparamref name="TContext"/>. It applies to every context of that type.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scope"/> is not a defined
    /// value.</exception>
    /// <exception cref="InvalidOperationException">Row security is already registered for
    /// <typeparamref name="TContext"/>.</exception>
    public static IServiceCollection AddPostgresTenantRls<TContext>(
        this IServiceCollection services,
        RlsScope scope = RlsScope.Transaction
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!Enum.IsDefined(scope))
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown RLS scope.");
        // A dropped second call would hide another scope.
        if (services.Any(item => item.ServiceType == typeof(PostgresTenantInterceptor<TContext>)))
            throw new InvalidOperationException(
                $"{nameof(AddPostgresTenantRls)}<{typeof(TContext)}> was already called; register row security once per context."
            );

        services.AddScoped(provider => new PostgresTenantInterceptor<TContext>(provider, scope));
        services.TryAddScoped<RlsTransactionLifetimes>();
        services.AddKeyedSingleton<IStorageVerification>(typeof(TContext), static (provider, _) =>
            new TenantRlsVerification<TContext>(provider.GetRequiredService<IServiceScopeFactory>())
        );
        return services
            .AddSaveCapability<TContext, RlsGuard<TContext>>(ServiceLifetime.Scoped)
            .ConfigureDbContext<TContext>(
                (provider, options) => options.UseRls<TContext>(provider)
            );
    }
}
