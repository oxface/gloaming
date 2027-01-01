using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

// Plans one listed generation in each attempt. It never releases: on PostgreSQL and SQL Server a
// transaction that does both can deadlock with a stop of the generation.
internal sealed partial class RecurringIntentWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<RecurringIntentWorker<TStore>> logger,
    WorkerPollingOptions polling,
    int maxExamined,
    TimeProvider timeProvider
) : RoundWorker<TStore, RecurringGeneration>(scopes, polling, timeProvider)
{
    protected override void RequireServices(IServiceProvider services)
    {
        _ = ResolveGenerations(services);
        _ = ResolveIntents(services);
        base.RequireServices(services);
    }

    protected override Task<IReadOnlyList<RecurringGeneration>> ListAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) => ResolveGenerations(services).ListGenerationsAsync(cancellationToken);

    protected override object KeyOf(RecurringGeneration item) => item.Key;

    protected override async Task<bool> RunBatchAsync(
        IServiceProvider services,
        DbTransaction transaction,
        RecurringGeneration item,
        CancellationToken cancellationToken
    )
    {
        var plan = await ResolveIntents(services)
            .PlanAsync(
                transaction,
                item.Key,
                item.Calendar,
                item.Missed,
                Now(),
                maxExamined,
                item.EnvelopeFactory,
                cancellationToken
            );
        return plan.MoreWork;
    }

    protected override void LogFailure(Exception failure, RecurringGeneration? item)
    {
        if (item is null)
            GenerationsNotListed(logger, failure);
        else
            PlanningFailed(
                logger,
                failure,
                item.Key.ScopeKey,
                item.Key.ScheduleId,
                item.Key.GenerationId
            );
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The recurring generations could not be listed; retrying in a fresh scope."
    )]
    private static partial void GenerationsNotListed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Recurrence planning failed for {ScopeKey}/{ScheduleId}/{GenerationId}; its occurrences may already be committed. Going on with the next generation."
    )]
    private static partial void PlanningFailed(
        ILogger logger,
        Exception exception,
        string scopeKey,
        Guid scheduleId,
        Guid generationId
    );

    private static IRecurringGenerationSource<TStore> ResolveGenerations(
        IServiceProvider services
    ) => services.GetRequiredService<IRecurringGenerationSource<TStore>>();

    private static IRecurringIntents<TStore> ResolveIntents(IServiceProvider services) =>
        services.GetRequiredService<IRecurringIntents<TStore>>();
}
