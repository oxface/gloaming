using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.EntityFrameworkCore;

/// <summary>
/// Installs the save coordinator: the native EF interceptor that runs the save capabilities a model
/// requires.
/// </summary>
/// <remarks>
/// The save coordinator is Gloaming's installed integration with the consumer's
/// <c>SaveChanges</c>. Registering a capability installs it on the options that EF's dependency
/// injection builds for the context;
/// <see cref="UseGloamingSaveCoordinator{TContext}(DbContextOptionsBuilder, IServiceProvider)"/>
/// installs it on options built elsewhere. It discovers nothing and fails closed: a save of a model
/// that declares a capability with no registration for that context throws before any capability
/// runs. It never begins, commits or rolls back a transaction.
/// </remarks>
public static class SaveCoordinatorDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Installs the save coordinator on options that no capability registration configures.
    /// </summary>
    /// <remarks>
    /// Options built by hand or in <c>OnConfiguring</c> need this call. For a context that EF's
    /// dependency injection configures, registering a capability makes it. Adds one native
    /// <c>SaveChanges</c> interceptor that runs the capabilities the context's model declares.
    /// Repeated installation is idempotent: the first one stays, in its place among the
    /// interceptors. It keeps each context lease's operation apart, so a factory or pool may share
    /// it. It resolves the registered <see cref="ISaveCapability{TContext}"/> services from
    /// <paramref name="provider"/>: pass the operation's provider when a capability is scoped.
    /// </remarks>
    public static DbContextOptionsBuilder UseGloamingSaveCoordinator<TContext>(
        this DbContextOptionsBuilder options,
        IServiceProvider provider
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);

        if (
            options
                .Options.FindExtension<CoreOptionsExtension>()
                ?.Interceptors?.Any(interceptor => interceptor is CapabilityInterceptor<TContext>)
            != true
        )
            options.AddInterceptors(new CapabilityInterceptor<TContext>(provider));

        return options;
    }

    /// <summary>Installs the save coordinator for the context these typed options build.</summary>
    /// <remarks>
    /// As <see cref="UseGloamingSaveCoordinator{TContext}(DbContextOptionsBuilder, IServiceProvider)"/>,
    /// for options built outside <c>AddDbContext</c>.
    /// </remarks>
    public static DbContextOptionsBuilder<TContext> UseGloamingSaveCoordinator<TContext>(
        this DbContextOptionsBuilder<TContext> options,
        IServiceProvider provider
    )
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)options).UseGloamingSaveCoordinator<TContext>(provider);
        return options;
    }
}
