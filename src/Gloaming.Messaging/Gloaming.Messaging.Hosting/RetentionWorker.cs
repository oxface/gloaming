using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Hosting;

// Deletes one batch of one listed entry in each attempt, by the entry's own period.
internal abstract class RetentionWorker<TStore, TEntry>(
    IServiceScopeFactory scopes,
    WorkerPollingOptions polling,
    int batchSize,
    TimeProvider timeProvider
) : RoundWorker<TStore, TEntry>(scopes, polling, timeProvider)
    where TEntry : class
{
    // The list can name the same rows twice with two periods. The longer one counts, because what the
    // shorter one deletes is gone.
    protected sealed override async Task<IReadOnlyList<TEntry>> ListAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var listed = await ListEntriesAsync(services, cancellationToken);
        return [.. listed.GroupBy(KeyOf).Select(same => same.MaxBy(PeriodOf)!)];
    }

    // Only a full batch calls for another round at once. A shorter one can have passed rows that
    // another transaction holds, and those wait for the round after the idle delay.
    protected sealed override async Task<bool> RunBatchAsync(
        IServiceProvider services,
        DbTransaction transaction,
        TEntry item,
        CancellationToken cancellationToken
    )
    {
        int deleted = await DeleteAsync(
            services,
            transaction,
            item,
            Cutoff(PeriodOf(item)),
            batchSize,
            cancellationToken
        );
        return deleted >= batchSize;
    }

    protected abstract Task<IReadOnlyList<TEntry>> ListEntriesAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    );

    protected abstract TimeSpan PeriodOf(TEntry entry);

    // Deletes at most one batch of what was finished before the cutoff, and returns the number of rows.
    protected abstract Task<int> DeleteAsync(
        IServiceProvider services,
        DbTransaction transaction,
        TEntry entry,
        DateTimeOffset cutoff,
        int batchSize,
        CancellationToken cancellationToken
    );

    // A period that reaches back before the first instant of the calendar deletes nothing.
    private DateTimeOffset Cutoff(TimeSpan period)
    {
        var now = Now();
        return period < now - DateTimeOffset.MinValue
            ? WholeMicrosecond(now - period)
            : DateTimeOffset.MinValue;
    }
}
