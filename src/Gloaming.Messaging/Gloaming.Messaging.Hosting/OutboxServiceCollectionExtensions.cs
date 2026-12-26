using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>The optional outbox worker.</summary>
public static class OutboxServiceCollectionExtensions
{
    /// <summary>Registers a sequential worker that resolves this module's dispatcher in a fresh scope per attempt.</summary>
    /// <remarks>
    /// Each attempt resolves <see cref="IOutboxDispatcher{TStore}"/> and
    /// <see cref="IOutboxConnectionSource{TStore}"/> in a fresh scope, opens one connection from the
    /// source and passes it to the dispatcher. Neither the worker nor the dispatcher closes the
    /// connection, so the scope's disposal must, for example through the scoped EF context or a
    /// scoped connection. Startup fails when either is not registered. Does not register the
    /// dispatcher, connection source or transport, create tables or save producer changes.
    /// Each call adds a worker, so a second call for the same store polls beside the first.
    /// The worker waits on the <see cref="TimeProvider"/> registered in the container, or on the
    /// system provider when none is. The worker is a singleton, so register it as a singleton too: a
    /// scoped registration fails startup under scope validation, and otherwise one instance lives as
    /// long as the host.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The polling delays.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A delay in <paramref name="options"/> is zero
    /// or negative, or longer than <see cref="int.MaxValue"/> milliseconds.</exception>
    public static IServiceCollection AddOutboxWorker<TStore>(
        this IServiceCollection services,
        WorkerPollingOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        var delays = PollingDelays.Create(options.IdleDelay, options.FailureDelay, nameof(options));

        services.AddSingleton<IHostedService>(provider => new OutboxWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<OutboxWorker<TStore>>>(),
            delays,
            provider.GetService<TimeProvider>() ?? TimeProvider.System
        ));

        return services;
    }
}
