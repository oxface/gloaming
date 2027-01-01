using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class DueIntentRetentionWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<DueIntentRetentionWorker<TStore>> logger,
    WorkerPollingOptions polling,
    int batchSize,
    TimeProvider timeProvider
) : RetentionWorker<TStore, DueIntentRetentionScope>(scopes, polling, batchSize, timeProvider)
{
    protected override void RequireServices(IServiceProvider services)
    {
        _ = ResolveSource(services);
        _ = ResolveRetention(services);
        base.RequireServices(services);
    }

    protected override Task<IReadOnlyList<DueIntentRetentionScope>> ListEntriesAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) => ResolveSource(services).ListScopesAsync(cancellationToken);

    protected override object KeyOf(DueIntentRetentionScope item) => item.ScopeKey;

    protected override TimeSpan PeriodOf(DueIntentRetentionScope entry) => entry.Period;

    protected override Task<int> DeleteAsync(
        IServiceProvider services,
        DbTransaction transaction,
        DueIntentRetentionScope entry,
        DateTimeOffset cutoff,
        int batchSize,
        CancellationToken cancellationToken
    ) =>
        ResolveRetention(services)
            .DeleteClosedBatchAsync(
                transaction,
                entry.ScopeKey,
                cutoff,
                batchSize,
                cancellationToken
            );

    protected override void LogFailure(Exception failure, DueIntentRetentionScope? item)
    {
        if (item is null)
            ScopesNotListed(logger, failure);
        else
            DeletionFailed(logger, failure, item.ScopeKey);
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The scopes of the due-intent retention could not be listed; retrying in a fresh scope."
    )]
    private static partial void ScopesNotListed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Due-intent retention failed for {ScopeKey}; its batch may already be deleted. Going on with the next scope."
    )]
    private static partial void DeletionFailed(
        ILogger logger,
        Exception exception,
        string scopeKey
    );

    private static IDueIntentRetentionSource<TStore> ResolveSource(IServiceProvider services) =>
        services.GetRequiredService<IDueIntentRetentionSource<TStore>>();

    private static IDueIntentRetention<TStore> ResolveRetention(IServiceProvider services) =>
        services.GetRequiredService<IDueIntentRetention<TStore>>();
}
