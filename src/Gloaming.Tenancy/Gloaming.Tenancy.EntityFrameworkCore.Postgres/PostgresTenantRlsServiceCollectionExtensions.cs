using Gloaming.EntityFrameworkCore;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Registers scoped native PostgreSQL tenant transaction setup without choosing admission or deploying policies.</summary>
public static class PostgresTenantRlsServiceCollectionExtensions
{
    /// <summary>Registers automatic tenant setup for caller-owned native transactions and installs
    /// it, with the save coordinator, on the options that EF's dependency injection builds for
    /// <typeparamref name="TContext"/>, as
    /// <see cref="PostgresTenantRlsDbContextOptionsBuilderExtensions.UseRls{TContext}"/> does on
    /// options built by hand. Register that context with scoped <c>AddDbContext</c>.</summary>
    /// <remarks>It also records the checks of
    /// <see cref="TenantRls.VerifyAsync(DbContext, string, CancellationToken)"/>
    /// under the key <c>typeof(TContext)</c>, so that <c>VerifyGloamingStorageAsync</c> makes them
    /// on the connection it is given, which must be the runtime login's. That call creates a
    /// <typeparamref name="TContext"/> in a scope of its own to read its model, and fails when the
    /// context can't be created without a current tenant.</remarks>
    /// <param name="services">The application's services.</param>
    /// <param name="scope">Whether commands outside a transaction may use a connection EF opened
    /// for a <typeparamref name="TContext"/>. It applies to every context of that type.</param>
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

    private sealed class RlsGuard<TContext>(PostgresTenantInterceptor<TContext> interceptor)
        : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => TenantRlsModelBuilderExtensions.CapabilityKey;

        public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

        public void Run(TContext context) => interceptor.ValidateSave(context);
    }
}
