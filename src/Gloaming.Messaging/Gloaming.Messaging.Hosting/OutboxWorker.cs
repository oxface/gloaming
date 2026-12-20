using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class OutboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<OutboxWorker<TStore>> logger,
    PollingDelays delays
) : SequentialWorker<OutboxWorker<TStore>.Attempt>(scopes, delays)
{
    protected override Attempt Resolve(IServiceProvider services) =>
        new(
            services.GetRequiredService<IOutboxDispatcher<TStore>>(),
            services.GetRequiredService<IOutboxConnectionSource<TStore>>()
        );

    protected override async Task<bool> AttemptAsync(
        Attempt attempt,
        CancellationToken cancellationToken
    )
    {
        // Neither the worker nor the dispatcher closes the connection; the attempt's scope does,
        // for example by disposing the context that owns it.
        var connection = await attempt.Connections.OpenAsync(cancellationToken);
        return await attempt.Dispatcher.DispatchNextAsync(connection, cancellationToken)
            != OutboxDispatchResult.NoWork;
    }

    protected override Exception? Unconfirmed(Exception failure) =>
        failure is OutboxFailureAccountingException or OutboxCompletionException ? failure : null;

    protected override void LogUnconfirmed(Exception failure)
    {
        switch (failure)
        {
            case OutboxFailureAccountingException accounting:
                AccountingNotConfirmed(logger, accounting, accounting.MessageId);
                break;
            case OutboxCompletionException completion:
                CompletionNotConfirmed(logger, completion, completion.MessageId);
                break;
        }
    }

    protected override void LogFailure(Exception failure) => DispatchFailed(logger, failure);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox failure accounting was not confirmed for {MessageId}; stopping the worker."
    )]
    private static partial void AccountingNotConfirmed(
        ILogger logger,
        Exception exception,
        Guid messageId
    );

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox completion was not confirmed for {MessageId}; stopping the worker."
    )]
    private static partial void CompletionNotConfirmed(
        ILogger logger,
        Exception exception,
        Guid messageId
    );

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Outbox dispatch failed; acceptance may already have occurred. Retrying in a fresh scope."
    )]
    private static partial void DispatchFailed(ILogger logger, Exception exception);

    // What one attempt calls, resolved in its scope.
    internal readonly record struct Attempt(
        IOutboxDispatcher<TStore> Dispatcher,
        IOutboxConnectionSource<TStore> Connections
    );
}
