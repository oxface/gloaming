using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>Outbox failure-policy registration and the optional outbox worker.</summary>
public static class OutboxServiceCollectionExtensions
{
    /// <summary>Registers one scoped policy; omission retains indefinite delayed retry with durable observations.</summary>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <typeparam name="TPolicy">The consumer policy.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">A policy is already registered for this store.</exception>
    public static IServiceCollection AddOutboxFailurePolicy<TStore, TPolicy>(
        this IServiceCollection services
    )
        where TPolicy : class, IOutboxFailurePolicy<TStore>
    {
        ArgumentNullException.ThrowIfNull(services);
        if (
            services.Any(item =>
                item.ServiceType == typeof(IOutboxFailurePolicy<TStore>) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                "An outbox failure policy is already registered for this store."
            );

        return services.AddScoped<IOutboxFailurePolicy<TStore>, TPolicy>();
    }

    /// <summary>Registers a sequential worker that resolves this module's dispatcher in a fresh scope per attempt.</summary>
    /// <remarks>
    /// Each attempt calls <paramref name="openConnection"/> with that scope's services and passes the
    /// connection it returns to the dispatcher. The delegate returns an open connection with no
    /// transaction on it. The connection belongs to the attempt's scope: neither the worker nor the
    /// dispatcher closes it, so the scope's disposal must, for example through the scoped EF context or a
    /// scoped connection. A context-backed store can pass the EF adapter's body for its context.
    /// Does not register the dispatcher or transport, create tables or save producer changes.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The polling delays.</param>
    /// <param name="openConnection">Returns the open connection one attempt dispatches on.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddOutboxWorker<TStore>(
        this IServiceCollection services,
        WorkerPollingOptions options,
        Func<IServiceProvider, CancellationToken, Task<DbConnection>> openConnection
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(openConnection);
        var delays = PollingDelays.Create(options.IdleDelay, options.FailureDelay, nameof(options));

        services.AddSingleton<IHostedService>(provider => new OutboxWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<OutboxWorker<TStore>>>(),
            delays,
            openConnection
        ));

        return services;
    }
}
