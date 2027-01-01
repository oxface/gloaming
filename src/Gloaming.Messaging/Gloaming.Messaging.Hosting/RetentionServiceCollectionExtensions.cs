using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>The optional retention workers, one for each table.</summary>
public static class RetentionServiceCollectionExtensions
{
    /// <summary>Registers a sequential worker that deletes this module's dispatched messages by
    /// age.</summary>
    /// <remarks>
    /// The worker goes round the routes that <see cref="IOutboxRetentionSource{TStore}"/> lists,
    /// each with a period of its own. Each attempt takes one of them in a fresh service scope: it
    /// begins one transaction from <see cref="IInboxTransactionSource{TStore}"/>, deletes one batch
    /// with <see cref="IOutboxRetention{TStore}.DeleteDispatchedBatchAsync"/>, commits and disposes
    /// the transaction. It does nothing else in that transaction, and never runs the deletion or
    /// the commit a second time. Startup fails when any of the three services is not registered.
    /// Waiting, leased and dead-lettered messages are kept. A deleted message takes its ID with it,
    /// which a producer can then enqueue again.
    /// The cutoff is the present minus the period of the route, by the host's clock: the
    /// <see cref="TimeProvider"/> registered in the container, or the system provider when none is,
    /// which also times the delays. The database's clock wrote the times that it is compared with,
    /// so a host whose clock is ahead deletes that much earlier. The worker is a singleton, so
    /// register the provider as a singleton too: a scoped registration fails startup under scope
    /// validation, and otherwise one instance lives as long as the host.
    /// The next attempt follows at once while the round has routes left or deleted a full batch of
    /// any, after <see cref="WorkerPollingOptions.IdleDelay"/> when a whole round deleted no full
    /// batch, and after <see cref="WorkerPollingOptions.FailureDelay"/> when the attempt threw. A
    /// route whose deletion threw is tried again in the next round, after the others.
    /// Each call adds a worker, so a second call for the same store deletes beside the first.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The polling delays. Set <see cref="WorkerPollingOptions.IdleDelay"/>,
    /// such as to an hour: its default is too short here and is refused.</param>
    /// <param name="batchSize">The most rows that one attempt deletes, from 1 through
    /// <see cref="MessagingStorageRules.MaxRetentionBatchSize"/>. They stay locked until its
    /// transaction ends.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="WorkerPollingOptions.IdleDelay"/>
    /// is shorter than one minute, <see cref="WorkerPollingOptions.FailureDelay"/> is zero or
    /// negative, one of them is longer than <see cref="int.MaxValue"/> milliseconds, or
    /// <paramref name="batchSize"/> is outside its limits.</exception>
    public static IServiceCollection AddOutboxRetentionWorker<TStore>(
        this IServiceCollection services,
        WorkerPollingOptions options,
        int batchSize = 100
    )
    {
        Admit(services, options, batchSize);

        return services.AddSingleton<IHostedService>(provider => new OutboxRetentionWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<OutboxRetentionWorker<TStore>>>(),
            options,
            batchSize,
            provider.GetService<TimeProvider>() ?? TimeProvider.System
        ));
    }

    /// <summary>Registers a sequential worker that deletes this module's processed receipts by
    /// age.</summary>
    /// <remarks>
    /// The worker goes round the lanes that <see cref="IInboxRetentionSource{TStore}"/> lists, each
    /// with a period of its own. Each attempt takes one of them in a fresh service scope: it begins
    /// one transaction from <see cref="IInboxTransactionSource{TStore}"/>, deletes one batch with
    /// <see cref="IInboxRetention{TStore}.DeleteProcessedBatchAsync"/>, commits and disposes the
    /// transaction. It does nothing else in that transaction, and never runs the deletion or the
    /// commit a second time. Startup fails when any of the three services is not registered.
    /// Waiting and dead-lettered deliveries are kept. A delivery whose receipt is deleted is no
    /// longer recognized: when it arrives again, its handler runs again. So keep receipts longer
    /// than a repeat can take to arrive.
    /// The cutoff is the present minus the period of the lane, by the host's clock: the
    /// <see cref="TimeProvider"/> registered in the container, or the system provider when none is,
    /// which also times the delays. The database's clock wrote the times that it is compared with,
    /// so a host whose clock is ahead deletes that much earlier. The worker is a singleton, so
    /// register the provider as a singleton too: a scoped registration fails startup under scope
    /// validation, and otherwise one instance lives as long as the host.
    /// The next attempt follows at once while the round has lanes left or deleted a full batch of
    /// any, after <see cref="WorkerPollingOptions.IdleDelay"/> when a whole round deleted no full
    /// batch, and after <see cref="WorkerPollingOptions.FailureDelay"/> when the attempt threw. A
    /// lane whose deletion threw is tried again in the next round, after the others.
    /// Each call adds a worker, so a second call for the same store deletes beside the first.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The polling delays. Set <see cref="WorkerPollingOptions.IdleDelay"/>,
    /// such as to an hour: its default is too short here and is refused.</param>
    /// <param name="batchSize">The most rows that one attempt deletes, from 1 through
    /// <see cref="MessagingStorageRules.MaxRetentionBatchSize"/>. They stay locked until its
    /// transaction ends.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="WorkerPollingOptions.IdleDelay"/>
    /// is shorter than one minute, <see cref="WorkerPollingOptions.FailureDelay"/> is zero or
    /// negative, one of them is longer than <see cref="int.MaxValue"/> milliseconds, or
    /// <paramref name="batchSize"/> is outside its limits.</exception>
    public static IServiceCollection AddInboxRetentionWorker<TStore>(
        this IServiceCollection services,
        WorkerPollingOptions options,
        int batchSize = 100
    )
    {
        Admit(services, options, batchSize);

        return services.AddSingleton<IHostedService>(provider => new InboxRetentionWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<InboxRetentionWorker<TStore>>>(),
            options,
            batchSize,
            provider.GetService<TimeProvider>() ?? TimeProvider.System
        ));
    }

    /// <summary>Registers a sequential worker that deletes this module's released and suppressed due intents by
    /// age.</summary>
    /// <remarks>
    /// The worker goes round the scopes that <see cref="IDueIntentRetentionSource{TStore}"/> lists,
    /// each with a period of its own. Each attempt takes one of them in a fresh service scope: it
    /// begins one transaction from <see cref="IInboxTransactionSource{TStore}"/>, deletes one batch
    /// with <see cref="IDueIntentRetention{TStore}.DeleteClosedBatchAsync"/>, commits and disposes
    /// the transaction. It does nothing else in that transaction, and never runs the deletion or
    /// the commit a second time. Startup fails when any of the three services is not registered.
    /// Pending due intents are kept however overdue. The occurrence key and the message ID of a
    /// deleted due intent can be staged again. So keep them longer than any retry of the change
    /// that staged them.
    /// The cutoff is the present minus the period of the scope, by the host's clock: the
    /// <see cref="TimeProvider"/> registered in the container, or the system provider when none is,
    /// which also times the delays. The database's clock wrote the times that it is compared with,
    /// so a host whose clock is ahead deletes that much earlier. The worker is a singleton, so
    /// register the provider as a singleton too: a scoped registration fails startup under scope
    /// validation, and otherwise one instance lives as long as the host.
    /// The next attempt follows at once while the round has scopes left or deleted a full batch of
    /// any, after <see cref="WorkerPollingOptions.IdleDelay"/> when a whole round deleted no full
    /// batch, and after <see cref="WorkerPollingOptions.FailureDelay"/> when the attempt threw. A
    /// scope whose deletion threw is tried again in the next round, after the others.
    /// Each call adds a worker, so a second call for the same store deletes beside the first.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's due-intent registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The polling delays. Set <see cref="WorkerPollingOptions.IdleDelay"/>,
    /// such as to an hour: its default is too short here and is refused.</param>
    /// <param name="batchSize">The most rows that one attempt deletes, from 1 through
    /// <see cref="MessagingStorageRules.MaxRetentionBatchSize"/>. They stay locked until its
    /// transaction ends.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="WorkerPollingOptions.IdleDelay"/>
    /// is shorter than one minute, <see cref="WorkerPollingOptions.FailureDelay"/> is zero or
    /// negative, one of them is longer than <see cref="int.MaxValue"/> milliseconds, or
    /// <paramref name="batchSize"/> is outside its limits.</exception>
    public static IServiceCollection AddDueIntentRetentionWorker<TStore>(
        this IServiceCollection services,
        WorkerPollingOptions options,
        int batchSize = 100
    )
    {
        Admit(services, options, batchSize);

        return services.AddSingleton<IHostedService>(
            provider => new DueIntentRetentionWorker<TStore>(
                provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<ILogger<DueIntentRetentionWorker<TStore>>>(),
                options,
                batchSize,
                provider.GetService<TimeProvider>() ?? TimeProvider.System
            )
        );
    }

    private static void Admit(
        IServiceCollection services,
        WorkerPollingOptions options,
        int batchSize
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.AdmitForRetention(nameof(options));
        MessagingStorageRules.AdmitRetentionBatchSize(batchSize);
    }
}
