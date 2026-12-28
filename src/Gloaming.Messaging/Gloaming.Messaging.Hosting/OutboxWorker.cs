using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class OutboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<OutboxWorker<TStore>> logger,
    WorkerPollingOptions polling,
    TimeProvider timeProvider
) : SequentialWorker(scopes, polling, timeProvider)
{
    protected override void RequireServices(IServiceProvider services) => _ = Resolve(services);

    protected override async Task<bool?> AttemptAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var (dispatcher, connections) = Resolve(services);
        // Neither the worker nor the dispatcher closes the connection; the attempt's scope does,
        // for example by disposing the context that owns it.
        var connection = await DatabaseCancellation.RunAsync(
            connections.OpenAsync,
            cancellationToken
        );
        return await dispatcher.DispatchNextAsync(connection, cancellationToken)
            != OutboxDispatchResult.NoWork;
    }

    protected override void LogFailure(Exception failure)
    {
        switch (failure)
        {
            case OutboxFailureAccountingException { RetainedEnvelopeUnreadable: true } accounting:
                UnreadableAccountingNotConfirmed(
                    logger,
                    accounting.AccountingFailure,
                    accounting.MessageId,
                    accounting.PublicationFailure.GetType().FullName
                );
                break;
            case OutboxFailureAccountingException accounting:
                AccountingNotConfirmed(logger, accounting, accounting.MessageId);
                break;
            case OutboxCompletionException completion:
                CompletionNotConfirmed(logger, completion, completion.MessageId);
                break;
            case OutboxClaimNotConfirmedException { MessageIds.Count: > 1 } claim:
                ClaimOfSeveralNotConfirmed(logger, claim, string.Join(", ", claim.MessageIds));
                break;
            case OutboxClaimNotConfirmedException claim:
                ClaimNotConfirmed(logger, claim, claim.MessageIds is [var only] ? only : null);
                break;
            default:
                DispatchFailed(logger, failure);
                break;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox failure accounting was not confirmed for {MessageId}; retrying in a fresh scope."
    )]
    private static partial void AccountingNotConfirmed(
        ILogger logger,
        Exception exception,
        Guid messageId
    );

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox failure accounting was not confirmed for {MessageId}, whose stored envelope is unreadable ({FailureType}); retrying in a fresh scope."
    )]
    private static partial void UnreadableAccountingNotConfirmed(
        ILogger logger,
        Exception accountingFailure,
        Guid messageId,
        string? failureType
    );

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox completion was not confirmed for {MessageId}; retrying in a fresh scope."
    )]
    private static partial void CompletionNotConfirmed(
        ILogger logger,
        Exception exception,
        Guid messageId
    );

    // Not critical: nothing was published, and the claim expires by itself.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Outbox claim was not confirmed for {MessageId}; nothing was published. Retrying in a fresh scope."
    )]
    private static partial void ClaimNotConfirmed(
        ILogger logger,
        Exception exception,
        Guid? messageId
    );

    // A claim of several messages is one entry too. The IDs are one text, because a structured log
    // can write a list as the name of its type. MessageId holds a single ID, or null.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Outbox claim was not confirmed for {MessageIds}; nothing was published. Retrying in a fresh scope."
    )]
    private static partial void ClaimOfSeveralNotConfirmed(
        ILogger logger,
        Exception exception,
        string messageIds
    );

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Outbox dispatch failed; acceptance may already have occurred. Retrying in a fresh scope."
    )]
    private static partial void DispatchFailed(ILogger logger, Exception exception);

    private static (IOutboxDispatcher<TStore>, IOutboxConnectionSource<TStore>) Resolve(
        IServiceProvider services
    ) =>
        (
            services.GetRequiredService<IOutboxDispatcher<TStore>>(),
            services.GetRequiredService<IOutboxConnectionSource<TStore>>()
        );
}
