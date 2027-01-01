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
    /// <see cref="PostgresTenantRlsDbContextOptionsBuilderExtensions.UseRls{TContext}(DbContextOptionsBuilder, IServiceProvider)"/>
    /// does on options built by hand. Register that context with scoped <c>AddDbContext</c>. The
    /// application begins the transactions.</para>
    /// <para>It also records the checks of <see cref="TenantRls.VerifyAsync"/> under the key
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
        services.TryAddSingleton<RlsTransactionLifetimes>();
        services.AddKeyedSingleton<IStorageVerification>(typeof(TContext), static (provider, _) =>
            new TenantRlsVerification<TContext>(provider.GetRequiredService<IServiceScopeFactory>())
        );
        return services
            .AddSaveCapability<TContext, RlsGuard<TContext>>(ServiceLifetime.Scoped)
            .ConfigureDbContext<TContext>(
                (provider, options) => options.UseRls<TContext>(provider)
            );
    }

    /// <summary>Registers the login of a tenantless lane for the one storage
    /// verification.</summary>
    /// <remarks>
    /// <para>It records the checks of <see cref="TenantRls.VerifyLaneAsync"/> under the key
    /// <c>typeof(TStore)</c>, so that <c>VerifyGloamingStorageAsync&lt;TStore&gt;</c> makes them on
    /// the connection it is given, which must be one of the lane's login. Use a key of the lane's
    /// own, such as its context type, and not that of the tenant context, which has another login:
    /// one connection can't pass for both. For the same reason the form of that call without a type
    /// argument fails when the application registers both.</para>
    /// <para>It installs nothing on the lane's context and checks nothing at run time.</para>
    /// </remarks>
    /// <typeparam name="TStore">The store key of what the lane uses, such as its context
    /// type.</typeparam>
    /// <param name="services">The application's services.</param>
    /// <param name="exemptRole">The exempt role that the tenant context's model declares for the
    /// lane: an unquoted lowercase PostgreSQL role name.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="exemptRole"/> is not an unquoted
    /// lowercase role name other than <c>public</c>, <c>none</c> or a <c>pg_</c> role.</exception>
    /// <exception cref="InvalidOperationException">A lane is already registered for
    /// <typeparamref name="TStore"/>.</exception>
    public static IServiceCollection AddPostgresTenantRlsLane<TStore>(
        this IServiceCollection services,
        string exemptRole
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        TenantRlsMetadata.ValidateRole(exemptRole, nameof(exemptRole));
        // A dropped second call would hide that its role is not verified.
        if (
            services.Any(item =>
                item.IsKeyedService
                && item.KeyedImplementationInstance is TenantRlsLaneVerification
                && Equals(item.ServiceKey, typeof(TStore))
            )
        )
            throw new InvalidOperationException(
                $"{nameof(AddPostgresTenantRlsLane)}<{typeof(TStore)}> was already called; register one lane per store key."
            );

        return services.AddKeyedSingleton<IStorageVerification>(
            typeof(TStore),
            new TenantRlsLaneVerification(typeof(TStore), exemptRole)
        );
    }
}
