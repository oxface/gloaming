using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

// Goes round the scopes that the source lists, one batch of one scope in each attempt. So every batch
// has a transaction and a service scope of its own, a large backlog in one scope doesn't keep the
// others waiting, and a scope whose release fails is passed until the next round.
internal sealed partial class DueIntentWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<DueIntentWorker<TStore>> logger,
    WorkerPollingOptions polling,
    int batchSize,
    TimeProvider timeProvider
) : SequentialWorker(scopes, polling, timeProvider)
{
    private readonly TimeProvider _timeProvider = timeProvider;

    // The scopes that the round still has to take.
    private Queue<string> _round = [];

    private bool _roundReleased;

    // The scope of the current attempt, or null while the attempt has none yet.
    private string? _scopeKey;

    protected override void RequireServices(IServiceProvider services)
    {
        _ = ResolveScopes(services);
        _ = ResolveIntents(services);
        _ = ResolveTransactions(services);
    }

    protected override async Task<bool?> AttemptAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        _scopeKey = null;
        if (_round.Count == 0)
        {
            var listed = await DatabaseCancellation.AwaitAndTranslateAsync(
                ListAsync(),
                cancellationToken
            );
            // The whole list is read first: one that breaks partway must leave no scopes behind.
            _round = new(listed.Distinct(StringComparer.Ordinal));
            _roundReleased = false;
        }

        if (!_round.TryDequeue(out _scopeKey))
            return false;

        var intents = ResolveIntents(services);
        var transactions = ResolveTransactions(services);
        await using var transaction = await DatabaseCancellation.AwaitAndTranslateAsync(
            BeginAsync(),
            cancellationToken
        );
        try
        {
            var released = await intents.ReleaseAsync(
                transaction.Transaction,
                _scopeKey,
                Cutoff(),
                batchSize,
                cancellationToken
            );
            await transaction.CommitAsync();
            _roundReleased |= released.Count > 0;
        }
        catch (Exception failure) when (IsReportable(failure, cancellationToken))
        {
            // Before the transaction is disposed: a disposal that fails too would replace it.
            Report(failure);
            return null;
        }

        return _round.Count > 0 || _roundReleased;

        // The application's sources can throw before they return their tasks.
        async Task<IReadOnlyList<string>> ListAsync() =>
            await ResolveScopes(services).ListScopesAsync(cancellationToken);

        async Task<IInboxTransaction> BeginAsync() =>
            await transactions.BeginAsync(cancellationToken);
    }

    protected override void LogFailure(Exception failure)
    {
        if (_scopeKey is null)
            ScopesNotListed(logger, failure);
        else
            ReleaseFailed(logger, failure, _scopeKey);
    }

    protected override void LogLoggerFault(Exception fault) => LogFailure(fault);

    // Due instants are whole microseconds, and the clock is finer.
    private DateTimeOffset Cutoff()
    {
        var now = _timeProvider.GetUtcNow();
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The due-intent scopes could not be listed; retrying in a fresh scope."
    )]
    private static partial void ScopesNotListed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Due-intent release failed for {ScopeKey}; its batch may already be committed. Going on with the next scope."
    )]
    private static partial void ReleaseFailed(ILogger logger, Exception exception, string scopeKey);

    private static IDueIntentScopeSource<TStore> ResolveScopes(IServiceProvider services) =>
        services.GetRequiredService<IDueIntentScopeSource<TStore>>();

    private static IDueIntents<TStore> ResolveIntents(IServiceProvider services) =>
        services.GetRequiredService<IDueIntents<TStore>>();

    private static IInboxTransactionSource<TStore> ResolveTransactions(IServiceProvider services) =>
        services.GetRequiredService<IInboxTransactionSource<TStore>>();
}
