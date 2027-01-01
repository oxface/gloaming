using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class OutboxRetentionWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<OutboxRetentionWorker<TStore>> logger,
    WorkerPollingOptions polling,
    int batchSize,
    TimeProvider timeProvider
) : RetentionWorker<TStore, OutboxRetentionRoute>(scopes, polling, batchSize, timeProvider)
{
    protected override void RequireServices(IServiceProvider services)
    {
        _ = ResolveSource(services);
        _ = ResolveRetention(services);
        base.RequireServices(services);
    }

    protected override Task<IReadOnlyList<OutboxRetentionRoute>> ListEntriesAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) => ResolveSource(services).ListRoutesAsync(cancellationToken);

    protected override object KeyOf(OutboxRetentionRoute item) => item.RouteKey;

    protected override TimeSpan PeriodOf(OutboxRetentionRoute entry) => entry.Period;

    protected override Task<int> DeleteAsync(
        IServiceProvider services,
        DbTransaction transaction,
        OutboxRetentionRoute entry,
        DateTimeOffset cutoff,
        int batchSize,
        CancellationToken cancellationToken
    ) =>
        ResolveRetention(services)
            .DeleteDispatchedBatchAsync(
                transaction,
                entry.RouteKey,
                cutoff,
                batchSize,
                cancellationToken
            );

    protected override void LogFailure(Exception failure, OutboxRetentionRoute? item)
    {
        if (item is null)
            RoutesNotListed(logger, failure);
        else
            DeletionFailed(logger, failure, item.RouteKey);
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The routes of the outbox retention could not be listed; retrying in a fresh scope."
    )]
    private static partial void RoutesNotListed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Outbox retention failed for {RouteKey}; its batch may already be deleted. Going on with the next route."
    )]
    private static partial void DeletionFailed(
        ILogger logger,
        Exception exception,
        string routeKey
    );

    private static IOutboxRetentionSource<TStore> ResolveSource(IServiceProvider services) =>
        services.GetRequiredService<IOutboxRetentionSource<TStore>>();

    private static IOutboxRetention<TStore> ResolveRetention(IServiceProvider services) =>
        services.GetRequiredService<IOutboxRetention<TStore>>();
}
