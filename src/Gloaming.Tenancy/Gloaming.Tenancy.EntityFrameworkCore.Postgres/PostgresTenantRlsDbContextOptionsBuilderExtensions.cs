using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Installs native PostgreSQL tenant transaction setup on options built by hand.</summary>
public static class PostgresTenantRlsDbContextOptionsBuilderExtensions
{
    /// <summary>Installs the native transaction/connection/command interceptor and existing save
    /// capabilities with the scope that
    /// <see cref="PostgresTenantRlsServiceCollectionExtensions.AddPostgresTenantRls{TContext}(IServiceCollection, RlsScope)"/>
    /// registered. That registration already installs it on the options EF's dependency injection
    /// builds, so only options built by hand need this call, including for a context built on
    /// another context's connection. Use scoped, unpooled options with the operation's provider.
    /// Repeated installation is idempotent.
    /// <para>A context whose model selects tables with <c>HasRls</c> or <c>HasRlsPolicy</c>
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

        options.UseGloamingSaveCoordinator<TContext>(provider);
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
