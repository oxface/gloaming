using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

/// <summary>The optional recurring-intent worker.</summary>
public static class RecurringIntentServiceCollectionExtensions
{
    /// <summary>Registers a sequential worker that plans this module's recurring intents.</summary>
    /// <remarks>
    /// The worker goes round the generations that <see cref="IRecurringGenerationSource{TStore}"/> lists.
    /// Each attempt takes one of them in a fresh service scope: it begins one transaction from
    /// <see cref="IInboxTransactionSource{TStore}"/>, calls
    /// <see cref="IRecurringIntents{TStore}.PlanAsync"/> once, commits and disposes the transaction. It
    /// does nothing else in that transaction, and never runs the planning or the commit a second time.
    /// Startup fails when any of the three services is not registered.
    /// The next attempt follows at once while the round has generations left or any of them has more
    /// work, after <see cref="WorkerPollingOptions.IdleDelay"/> when a whole round left none, and after
    /// <see cref="WorkerPollingOptions.FailureDelay"/> when the attempt threw. A generation whose
    /// planning threw is tried again in the next round, after the others.
    /// Planning stages the next occurrence once the one before it is due. Keep the idle delay shorter than
    /// the shortest time between two occurrences: one that passes before a round stages it is missed,
    /// and the generation's policy decides about it.
    /// The observed instant is the host's: the <see cref="TimeProvider"/> registered in the container, or
    /// the system provider when none is, which also times the delays. The worker is a singleton, so
    /// register it as a singleton too: a scoped registration fails startup under scope validation, and
    /// otherwise one instance lives as long as the host.
    /// Does not register or stop generations, and does not release what it staged: the due-intent worker of
    /// <see cref="DueIntentServiceCollectionExtensions.AddDueIntentWorker{TStore}"/> does that.
    /// Each call adds a worker, so a second call for the same store polls beside the first.
    /// </remarks>
    /// <typeparam name="TStore">The key naming the module's recurring-intent registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The polling delays.</param>
    /// <param name="maxExamined">The most elapsed occurrences that one attempt steps through, at least
    /// 1. The generation stays locked until its transaction ends.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A delay in <paramref name="options"/> is zero
    /// or negative, or longer than <see cref="int.MaxValue"/> milliseconds, or
    /// <paramref name="maxExamined"/> is less than 1.</exception>
    public static IServiceCollection AddRecurringIntentWorker<TStore>(
        this IServiceCollection services,
        WorkerPollingOptions options,
        int maxExamined = 100
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.Admit(nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxExamined, 1);

        services.AddSingleton<IHostedService>(provider => new RecurringIntentWorker<TStore>(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<RecurringIntentWorker<TStore>>>(),
            options,
            maxExamined,
            provider.GetService<TimeProvider>() ?? TimeProvider.System
        ));

        return services;
    }
}
