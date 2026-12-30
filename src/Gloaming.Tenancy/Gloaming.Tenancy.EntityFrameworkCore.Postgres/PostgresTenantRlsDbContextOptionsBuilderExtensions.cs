using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Installs PostgreSQL tenant row security on options built by hand.</summary>
public static class PostgresTenantRlsDbContextOptionsBuilderExtensions
{
    /// <summary>Installs the tenant row security interceptor and the save coordinator on the
    /// options.</summary>
    /// <remarks>
    /// <para>It uses the <see cref="RlsScope"/> that
    /// <see cref="PostgresTenantRlsServiceCollectionExtensions.AddPostgresTenantRls{TContext}(IServiceCollection, RlsScope)"/>
    /// registered. That registration already installs both on the options that EF's dependency
    /// injection builds, so only options built by hand need this call, including for a context
    /// built on another context's connection. Use scoped, unpooled options with the operation's
    /// provider. A repeated call has no further effect.</para>
    /// <para>A context whose model selects tables with <c>HasRls</c> or <c>HasRlsPolicy</c> may
    /// adopt, through <c>UseTransaction</c>, the open transaction that another such context began
    /// and initialized for this context's setting and the operation tenant, while the transaction's
    /// setting still equals that tenant. The other context may belong to another scope of the same
    /// application service provider, and not to another provider. The adopting context is
    /// bound to that one owner lifetime: it can't commit or roll back the transaction, and after
    /// the owner commits, rolls back or disposes it, the adopting context's commands and savepoints
    /// are rejected, even if the transaction object is reused. Transactions that no such owner
    /// began, including ones begun on a connection-scope session, and ambient transactions are
    /// rejected. A context that selects no table performs none of these checks, even when its model
    /// declares a setting with <c>HasRlsSetting</c>.</para>
    /// </remarks>
    /// <typeparam name="TContext">The context type the options build.</typeparam>
    /// <param name="options">The context's scoped options.</param>
    /// <param name="provider">The operation's scoped service provider.</param>
    /// <returns>The same options builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">Row security is not registered for
    /// <typeparamref name="TContext"/> with <c>AddPostgresTenantRls</c>.</exception>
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

    /// <summary>Installs the tenant row security interceptor and the save coordinator on these typed
    /// options.</summary>
    /// <remarks>
    /// As <see cref="UseRls{TContext}(DbContextOptionsBuilder, IServiceProvider)"/>, and returns the
    /// typed builder, whose <see cref="DbContextOptionsBuilder{TContext}.Options"/> a
    /// <typeparamref name="TContext"/> constructor takes.
    /// </remarks>
    /// <typeparam name="TContext">The context type the options build.</typeparam>
    /// <param name="options">The context's scoped options.</param>
    /// <param name="provider">The operation's scoped service provider.</param>
    /// <returns>The same options builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">Row security is not registered for
    /// <typeparamref name="TContext"/> with <c>AddPostgresTenantRls</c>.</exception>
    public static DbContextOptionsBuilder<TContext> UseRls<TContext>(
        this DbContextOptionsBuilder<TContext> options,
        IServiceProvider provider
    )
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)options).UseRls<TContext>(provider);
        return options;
    }
}
