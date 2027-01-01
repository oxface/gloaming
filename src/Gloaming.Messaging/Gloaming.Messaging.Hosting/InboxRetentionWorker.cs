using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class InboxRetentionWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<InboxRetentionWorker<TStore>> logger,
    WorkerPollingOptions polling,
    int batchSize,
    TimeProvider timeProvider
) : RetentionWorker<TStore, InboxRetentionLane>(scopes, polling, batchSize, timeProvider)
{
    protected override void RequireServices(IServiceProvider services)
    {
        _ = ResolveSource(services);
        _ = ResolveRetention(services);
        base.RequireServices(services);
    }

    protected override Task<IReadOnlyList<InboxRetentionLane>> ListEntriesAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) => ResolveSource(services).ListLanesAsync(cancellationToken);

    protected override object KeyOf(InboxRetentionLane item) =>
        (item.SubscriptionKey, item.ProducerKey);

    protected override TimeSpan PeriodOf(InboxRetentionLane entry) => entry.Period;

    protected override Task<int> DeleteAsync(
        IServiceProvider services,
        DbTransaction transaction,
        InboxRetentionLane entry,
        DateTimeOffset cutoff,
        int batchSize,
        CancellationToken cancellationToken
    ) =>
        ResolveRetention(services)
            .DeleteProcessedBatchAsync(
                transaction,
                entry.SubscriptionKey,
                entry.ProducerKey,
                cutoff,
                batchSize,
                cancellationToken
            );

    protected override void LogFailure(Exception failure, InboxRetentionLane? item)
    {
        if (item is null)
            LanesNotListed(logger, failure);
        else
            DeletionFailed(logger, failure, item.SubscriptionKey, item.ProducerKey);
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The lanes of the inbox retention could not be listed; retrying in a fresh scope."
    )]
    private static partial void LanesNotListed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Inbox retention failed for {SubscriptionKey}/{ProducerKey}; its batch may already be deleted. Going on with the next lane."
    )]
    private static partial void DeletionFailed(
        ILogger logger,
        Exception exception,
        string subscriptionKey,
        string producerKey
    );

    private static IInboxRetentionSource<TStore> ResolveSource(IServiceProvider services) =>
        services.GetRequiredService<IInboxRetentionSource<TStore>>();

    private static IInboxRetention<TStore> ResolveRetention(IServiceProvider services) =>
        services.GetRequiredService<IInboxRetention<TStore>>();
}
