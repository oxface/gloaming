using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Hosting;

// Goes round the items that the application's source lists, one batch of one item in each attempt. So
// every batch has a transaction and a service scope of its own, a large backlog of one item doesn't keep
// the others waiting, and an item whose batch fails is passed until the next round.
internal abstract class RoundWorker<TStore, TItem>(
    IServiceScopeFactory scopes,
    WorkerPollingOptions polling,
    TimeProvider timeProvider
) : SequentialWorker(scopes, polling, timeProvider)
    where TItem : class
{
    private readonly TimeProvider _timeProvider = timeProvider;

    // The items that the round still has to take.
    private Queue<TItem> _round = [];

    private bool _roundFoundWork;

    // The item of the current attempt, or null while the attempt has none yet.
    private TItem? _item;

    protected override void RequireServices(IServiceProvider services) =>
        _ = ResolveTransactions(services);

    protected sealed override async Task<bool?> AttemptAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        _item = null;
        if (_round.Count == 0)
        {
            var listed = await DatabaseCancellation.AwaitAndTranslateAsync(
                ListRoundAsync(),
                cancellationToken
            );
            // The whole list is read first: one that breaks partway must leave no items behind.
            _round = new(listed.DistinctBy(KeyOf));
            _roundFoundWork = false;
        }

        if (!_round.TryDequeue(out _item))
            return false;

        var transactions = ResolveTransactions(services);
        await using var transaction = await DatabaseCancellation.AwaitAndTranslateAsync(
            BeginAsync(),
            cancellationToken
        );
        try
        {
            bool foundWork = await RunBatchAsync(
                services,
                transaction.Transaction,
                _item,
                cancellationToken
            );
            await transaction.CommitAsync();
            _roundFoundWork |= foundWork;
        }
        catch (Exception failure) when (IsReportable(failure, cancellationToken))
        {
            // Before the transaction is disposed: a disposal that fails too would replace it.
            Report(failure);
            return null;
        }

        return _round.Count > 0 || _roundFoundWork;

        // The application's sources can throw before they return their tasks.
        async Task<IReadOnlyList<TItem>> ListRoundAsync() =>
            await ListAsync(services, cancellationToken);

        async Task<IInboxTransaction> BeginAsync() =>
            await transactions.BeginAsync(cancellationToken);
    }

    // Asks the application's source for the items of one round.
    protected abstract Task<IReadOnlyList<TItem>> ListAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    );

    // What tells two items apart. An item that is listed again has one turn, at its first place.
    protected abstract object KeyOf(TItem item);

    // Runs one batch of one item in the attempt's transaction, without committing it, and reports
    // whether another round should follow at once.
    protected abstract Task<bool> RunBatchAsync(
        IServiceProvider services,
        DbTransaction transaction,
        TItem item,
        CancellationToken cancellationToken
    );

    // Logs the failure of an item's batch, or of the listing when there is no item.
    protected abstract void LogFailure(Exception failure, TItem? item);

    protected sealed override void LogFailure(Exception failure) => LogFailure(failure, _item);

    protected sealed override void LogLoggerFault(Exception fault) => LogFailure(fault);

    // The stores take whole microseconds, and the clock is finer.
    protected DateTimeOffset Now() => WholeMicrosecond(_timeProvider.GetUtcNow());

    // Rounds down, so a cutoff never passes the exact one.
    protected static DateTimeOffset WholeMicrosecond(DateTimeOffset instant) =>
        instant.AddTicks(-(instant.Ticks % TimeSpan.TicksPerMicrosecond));

    private static IInboxTransactionSource<TStore> ResolveTransactions(IServiceProvider services) =>
        services.GetRequiredService<IInboxTransactionSource<TStore>>();
}
