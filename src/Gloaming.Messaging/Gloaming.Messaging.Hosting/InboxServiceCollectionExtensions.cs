using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>The optional inbox worker.</summary>
public static class InboxServiceCollectionExtensions
{
    /// <summary>Registers a sequential worker for one subscription of a registered processor.</summary>
    /// <remarks>
    /// Each attempt resolves <see cref="IInboxProcessor{TStore}"/>, the subscription's keyed
    /// <see cref="IInboxHandler{TStore}"/> and <see cref="IInboxTransactionSource{TStore}"/> in a
    /// fresh scope. It begins one transaction from the source, runs one processing step in it,
    /// commits when the step returns and disposes the transaction either way; it never runs the
    /// step or the commit a second time; the next attempt, after the failure delay when this one
    /// threw, starts in a fresh scope. Startup fails when any of the three is not registered;
    /// register the handler with
    /// <see cref="MessagingServiceCollectionExtensions.AddInboxHandler{TStore, THandler}"/>. It also
    /// fails when <see cref="IInboxTransactionSource{TStore}.VerifyInboxStep"/> throws, as the EF
    /// adapter's source does for a context with <c>EnableRetryOnFailure</c>.
    /// With a <paramref name="batchSize"/> above 1 a step processes up to that many deliveries in its
    /// one transaction, and the handler comes from a fresh scope for each delivery, in which the
    /// worker first awaits <see cref="IInboxTransactionJoin{TStore}"/> if one is registered. A scope
    /// that can't be set up is charged to no delivery: the step is rolled back. After a step that
    /// threw, the worker takes one delivery at a time for as many attempts as
    /// <paramref name="batchSize"/> that find work. A step that processed nothing and recorded a
    /// failure is followed by <see cref="WorkerPollingOptions.FailureDelay"/>.
    /// Does not create schemas or establish trusted tenants.
    /// Each call adds a worker, so a second call for the same store polls beside the first.
    /// The worker waits on the <see cref="TimeProvider"/> registered in the container, or on the
    /// system provider when none is. The worker is a singleton, so register it as a singleton too: a
    /// scoped registration fails startup under scope validation, and otherwise one instance lives as
    /// long as the host.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="subscriptionKey">The subscription to process.</param>
    /// <param name="options">The polling delays.</param>
    /// <param name="batchSize">The most deliveries that one attempt processes, from 1 through
    /// <see cref="MessagingStorageRules.MaxProcessingBatchSize"/>.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A delay in <paramref name="options"/> is zero
    /// or negative, or longer than <see cref="int.MaxValue"/> milliseconds, or
    /// <paramref name="batchSize"/> is outside its limits.</exception>
    /// <exception cref="ArgumentException"><see cref="MessagingStorageRules.AdmitKey"/> refuses
    /// <paramref name="subscriptionKey"/>.</exception>
    public static IServiceCollection AddInboxWorker<TStore>(
        this IServiceCollection services,
        string subscriptionKey,
        WorkerPollingOptions options,
        int batchSize = 1
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        ArgumentNullException.ThrowIfNull(options);
        options.Admit(nameof(options));
        MessagingStorageRules.AdmitProcessingBatchSize(batchSize);

        services.AddSingleton<IHostedService>(provider => new InboxWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<InboxWorker<TStore>>>(),
            subscriptionKey,
            options,
            batchSize,
            provider.GetService<TimeProvider>() ?? TimeProvider.System
        ));

        return services;
    }
}
