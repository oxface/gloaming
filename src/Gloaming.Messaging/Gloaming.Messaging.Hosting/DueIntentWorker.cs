using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

// Releases one batch of one listed scope in each attempt.
internal sealed partial class DueIntentWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<DueIntentWorker<TStore>> logger,
    WorkerPollingOptions polling,
    int batchSize,
    TimeProvider timeProvider
) : RoundWorker<TStore, string>(scopes, polling, timeProvider)
{
    protected override void RequireServices(IServiceProvider services)
    {
        _ = ResolveScopes(services);
        _ = ResolveIntents(services);
        base.RequireServices(services);
    }

    protected override Task<IReadOnlyList<string>> ListAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) => ResolveScopes(services).ListScopesAsync(cancellationToken);

    protected override object KeyOf(string item) => item;

    protected override async Task<bool> RunBatchAsync(
        IServiceProvider services,
        DbTransaction transaction,
        string item,
        CancellationToken cancellationToken
    )
    {
        var released = await ResolveIntents(services)
            .ReleaseAsync(transaction, item, Now(), batchSize, cancellationToken);
        return released.Count > 0;
    }

    protected override void LogFailure(Exception failure, string? item)
    {
        if (item is null)
            ScopesNotListed(logger, failure);
        else
            ReleaseFailed(logger, failure, item);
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
}
