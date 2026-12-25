using Gloaming.EntityFrameworkCore;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Registers scoped native PostgreSQL tenant transaction setup without choosing admission or deploying policies.</summary>
public static class PostgresTenantRegistration
{
    /// <summary>Registers automatic tenant setup for caller-owned native transactions and installs
    /// it, with the save coordinator, on the options that EF's dependency injection builds for
    /// <typeparamref name="TContext"/>, as <see cref="UseRls{TContext}"/> does on options built by
    /// hand. Register that context with scoped <c>AddDbContext</c>.</summary>
    /// <remarks>It also records the checks of
    /// <see cref="TenantRowSecurityInventory.VerifyAsync(DbContext, string, CancellationToken)"/>
    /// under the key <c>typeof(TContext)</c>, so that <c>VerifyGloamingStorageAsync</c> makes them
    /// on the connection it is given, which must be the runtime login's. That call creates a
    /// <typeparamref name="TContext"/> in a scope of its own to read its model, and fails when the
    /// context can't be created without a current tenant.</remarks>
    /// <param name="services">The application's services.</param>
    /// <param name="scope">Whether commands outside a transaction may use a connection EF opened
    /// for a <typeparamref name="TContext"/>. It applies to every context of that type.</param>
    /// <exception cref="InvalidOperationException">Row security is already registered for
    /// <typeparamref name="TContext"/>.</exception>
    public static IServiceCollection AddPostgresTenantRowSecurity<TContext>(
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
                $"{nameof(AddPostgresTenantRowSecurity)}<{typeof(TContext)}> was already called; register row security once per context."
            );

        services.AddScoped(provider => new PostgresTenantInterceptor<TContext>(provider, scope));
        services.TryAddScoped<RlsTransactionLifetimes>();
        services.AddKeyedSingleton<IStorageVerification>(typeof(TContext), static (provider, _) =>
            new TenantRowSecurityVerification<TContext>(
                provider.GetRequiredService<IServiceScopeFactory>()
            )
        );
        return services
            .TryAddGloamingCapability<TContext, RlsGuard<TContext>>(ServiceLifetime.Scoped)
            .ConfigureDbContext<TContext>(
                (provider, options) => options.UseRls<TContext>(provider)
            );
    }

    private sealed class RlsGuard<TContext>(PostgresTenantInterceptor<TContext> interceptor)
        : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => TenantRowSecurityExtensions.CapabilityKey;

        public CapabilityPhase Phase => CapabilityPhase.Validate;

        public void Run(TContext context) => interceptor.ValidateSave(context);
    }

    /// <summary>Installs the native transaction/connection/command interceptor and existing save
    /// capabilities with the scope that
    /// <see cref="AddPostgresTenantRowSecurity{TContext}(IServiceCollection, RlsScope)"/>
    /// registered. That registration already installs it on the options EF's dependency injection
    /// builds, so only options built by hand need this call, including for a context built on
    /// another context's connection. Use scoped, unpooled options with the operation's provider.
    /// Repeated installation is idempotent.
    /// <para>A context whose model selects tables with <c>WithRls</c> or <c>WithRlsPolicy</c>
    /// may adopt, through <c>UseTransaction</c>, the open transaction that another selected
    /// context in the same operation scope began and initialized for this context's setting and
    /// the operation tenant, while the transaction's setting still equals that tenant. The
    /// adopting context is bound to that one owner lifetime: it can't commit or roll back the
    /// transaction, and after the owner commits, rolls back or disposes it, the adopting
    /// context's commands and savepoints are rejected, even if the native transaction object is
    /// reused. Transactions no participating owner began, including ones begun on a
    /// connection-scope session, and ambient transactions are rejected. A context that selects
    /// no table performs none of these checks, even when its model declares a setting with
    /// <c>HasRlsSetting</c>.</para></summary>
    /// <param name="options">The context's scoped options.</param>
    /// <param name="provider">The operation's scoped service provider.</param>
    public static DbContextOptionsBuilder UseRls<TContext>(
        this DbContextOptionsBuilder options,
        IServiceProvider provider
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);

        options.ConfigureGloamingCapabilities<TContext>(provider);
        var interceptor = provider.GetRequiredService<PostgresTenantInterceptor<TContext>>();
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
