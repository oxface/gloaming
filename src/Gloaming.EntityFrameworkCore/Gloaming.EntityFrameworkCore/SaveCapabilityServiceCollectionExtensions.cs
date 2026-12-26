using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.EntityFrameworkCore;

/// <summary>
/// Registers the implementations of save capabilities per context type, with the save coordinator
/// that runs them.
/// </summary>
public static class SaveCapabilityServiceCollectionExtensions
{
    /// <summary>
    /// Registers a save capability for one context type and installs the save coordinator that runs
    /// it.
    /// </summary>
    /// <typeparam name="TContext">The saving context type.</typeparam>
    /// <typeparam name="TCapability">The capability, constructed by the service provider.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <param name="lifetime">
    /// The capability's lifetime: singleton for a stateless capability, scoped for one that takes
    /// scoped services.
    /// </param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="lifetime"/> is not a defined
    /// value.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TCapability"/> is already
    /// registered for <typeparamref name="TContext"/> with another lifetime.</exception>
    /// <remarks>
    /// Registers <typeparamref name="TCapability"/> as <see cref="ISaveCapability{TContext}"/> with
    /// <c>TryAddEnumerable</c>: registering the same capability type again for the context with the
    /// same lifetime is ignored. Two capability types of one context with the same key fail every
    /// save of a model that declares a capability.
    /// <para>
    /// The save coordinator is installed through EF's <c>ConfigureDbContext</c>, so it applies to
    /// <c>AddDbContext</c>, a pool or a factory of <typeparamref name="TContext"/>, but not to options
    /// built elsewhere. EF applies configurations in registration order: register the capability after
    /// <c>AddDbContext</c> to run it after the interceptors added there. Registered before, it doesn't
    /// see the rows that those interceptors add or edit.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddSaveCapability<TContext, TCapability>(
        this IServiceCollection services,
        ServiceLifetime lifetime = ServiceLifetime.Singleton
    )
        where TContext : DbContext
        where TCapability : class, ISaveCapability<TContext>
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!Enum.IsDefined(lifetime))
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        // TryAddEnumerable would drop the other lifetime.
        if (
            services.Any(item =>
                item.ServiceType == typeof(ISaveCapability<TContext>)
                && !item.IsKeyedService
                && item.ImplementationType == typeof(TCapability)
                && item.Lifetime != lifetime
            )
        )
            throw new InvalidOperationException(
                $"{typeof(ISaveCapability<TContext>)} is already registered by {typeof(TCapability)} with another lifetime; register it once."
            );

        services.TryAddEnumerable(
            ServiceDescriptor.Describe(
                typeof(ISaveCapability<TContext>),
                typeof(TCapability),
                lifetime
            )
        );
        return services.InstallSaveCoordinator<TContext>();
    }

    // Installs the save coordinator on the options EF's DI builds for the context, in the order of
    // the registrations. A repeated installation adds no second coordinator.
    internal static IServiceCollection InstallSaveCoordinator<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext =>
        services.ConfigureDbContext<TContext>(
            (provider, options) => options.UseGloamingSaveCoordinator<TContext>(provider)
        );
}
