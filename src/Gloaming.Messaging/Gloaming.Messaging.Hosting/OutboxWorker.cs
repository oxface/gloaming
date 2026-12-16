using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class OutboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<OutboxWorker<TStore>> logger,
    PollingDelays delays,
    Func<IServiceProvider, CancellationToken, Task<DbConnection>> openConnection
) : SequentialWorker<IOutboxDispatcher<TStore>>(scopes, delays)
{
    protected override IOutboxDispatcher<TStore> Resolve(IServiceProvider services) =>
        services.GetRequiredService<IOutboxDispatcher<TStore>>();

    protected override async Task<bool> AttemptAsync(
        IServiceProvider services,
        IOutboxDispatcher<TStore> operation,
        CancellationToken cancellationToken
    )
    {
        // The connection belongs to the attempt's scope, which closes it on disposal.
        var connection = await openConnection(services, cancellationToken);
        return await operation.DispatchNextAsync(connection, cancellationToken)
            != OutboxDispatchResult.NoWork;
    }

    protected override bool IsUnconfirmed(Exception failure) =>
        failure is OutboxFailureAccountingException or OutboxCompletionException;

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
}
