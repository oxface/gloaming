using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.EntityFrameworkCore.Hosting;

internal sealed partial class OutboxWorker<TDbContext>(
    IServiceScopeFactory scopes,
    ILogger<OutboxWorker<TDbContext>> logger,
    PollingDelays delays
) : SequentialWorker<IOutboxDispatcher<TDbContext>>(scopes, delays)
    where TDbContext : DbContext
{
    protected override async Task<bool> AttemptAsync(
        IOutboxDispatcher<TDbContext> operation,
        CancellationToken cancellationToken
    ) => await operation.DispatchNextAsync(cancellationToken) != OutboxDispatchResult.NoWork;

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
