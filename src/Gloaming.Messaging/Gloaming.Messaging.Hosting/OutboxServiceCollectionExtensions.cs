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
    /// With a <paramref name="batchSize"/> of 1 an attempt calls
    /// <see cref="IOutboxDispatcher{TStore}.DispatchNextAsync"/>. With a larger one it calls
    /// <see cref="IOutboxDispatcher{TStore}.DispatchBatchAsync"/>, whose publications overlap, so
    /// the publisher must take overlapping calls on one instance
    /// (<see cref="IMessagePublisher.PublishAsync"/>). The next attempt then follows at once while
    /// batches claim messages, after <see cref="WorkerPollingOptions.IdleDelay"/> when a batch
    /// claims none, and after <see cref="WorkerPollingOptions.FailureDelay"/> when a batch published
    /// nothing and recorded at least one failure.
    /// The worker waits on the <see cref="TimeProvider"/> registered in the container, or on the
    /// system provider when none is. The worker is a singleton, so register it as a singleton too: a
    /// scoped registration fails startup under scope validation, and otherwise one instance lives as
    /// long as the host.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The polling delays.</param>
    /// <param name="batchSize">The most messages that one attempt claims, from 1 through
    /// <see cref="MessagingStorageRules.MaxDispatchBatchSize"/>.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A delay in <paramref name="options"/> is zero
    /// or negative, or longer than <see cref="int.MaxValue"/> milliseconds, or
    /// <paramref name="batchSize"/> is outside its limits.</exception>
    public static IServiceCollection AddOutboxWorker<TStore>(
        this IServiceCollection services,
        WorkerPollingOptions options,
        int batchSize = 1
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.Admit(nameof(options));
        MessagingStorageRules.AdmitDispatchBatchSize(batchSize);

        services.AddSingleton<IHostedService>(provider => new OutboxWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<OutboxWorker<TStore>>>(),
            options,
            batchSize,
            provider.GetService<TimeProvider>() ?? TimeProvider.System
        ));

        return services;
    }
}
